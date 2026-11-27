using System.Text.Json;
using GUM.SDK.Internal;

namespace GUM.SDK;

/// <summary>
/// Комната, в которой находится игрок. Объект «живой»: GUM присылает каждое изменение (вход и выход игроков,
/// владелец, свойства комнаты и игроков), и SDK сам обновляет <see cref="Players"/>, <see cref="Properties"/>
/// и <see cref="RoomPlayer.Properties"/>. Поэтому UI может просто читать их каждый кадр, без опроса и
/// без своей синхронизации.
/// <code>
/// var room = await gum.JoinRoom("duel");
/// await room.SendEvent("money", -10);              // GUM проверит правила шаблона и применит изменение
/// var money = room.Me.Get&lt;int&gt;("money");     // то же значение видят все игроки комнаты
/// </code>
/// <para>
/// Изменения состояния проходят через GUM: он проверяет их по правилам шаблона комнаты из панели (кто может
/// менять, тип, min/max, шаг, привязка к ресурсу) и рассылает итог всем. Методы возвращают false, если GUM
/// отклонил изменение; причина — в <see cref="GUMClientBase.LastError"/>.
/// </para>
/// События вызываются в потоке, где был создан <see cref="GUMClient"/> (в Unity — в главном), если у него есть
/// SynchronizationContext; иначе — в фоновом потоке SDK.
/// </summary>
public sealed class Room
{
    private readonly GUMClient gum;
    private readonly object gate = new();
    private readonly List<(long Sequence, TaskCompletionSource<bool> Done)> waiters = [];
    private IReadOnlyList<RoomPlayer> players = [];
    private long applied;
    private volatile bool active = true;

    internal Room(GUMClient gum, RoomWire snapshot)
    {
        this.gum = gum;
        Id = snapshot.Id;
        Load(snapshot);
    }

    public Guid Id { get; }
    public string Name { get; private set; } = "";
    /// <summary>Тип комнаты — код шаблона из панели (по нему GUM берёт правила свойств); null — без шаблона.</summary>
    public string? Type { get; private set; }
    public RoomStatus Status { get; private set; }
    public int MaxPlayers { get; private set; }
    public bool IsPrivate { get; private set; }
    /// <summary>Комнату создал подбор игроков (<see cref="GUMClient.FindMatch"/>).</summary>
    public bool IsMatchRoom { get; private set; }
    public Guid OwnerId { get; private set; }

    /// <summary>Игроки в порядке входа. Список заменяется при изменениях — его можно читать в любой момент.</summary>
    public IReadOnlyList<RoomPlayer> Players => players;

    /// <summary>Текущий игрок.</summary>
    public RoomPlayer Me => players.FirstOrDefault(p => p.IsMe) ?? RoomPlayer.Missing(this, gum.PlayerId);

    public RoomPlayer? Owner => players.FirstOrDefault(p => p.Id == OwnerId);

    /// <summary>Текущий игрок — владелец комнаты.</summary>
    public bool IsOwner => OwnerId == gum.PlayerId;

    /// <summary>Свойства комнаты (общие для всех).</summary>
    public Properties Properties { get; private set; } = Properties.Empty;

    /// <summary>false — игрок вышел, исключён или комната удалена; изменения больше не приходят.</summary>
    public bool IsActive => active;

    public RoomPlayer? FindPlayer(Guid playerId) => players.FirstOrDefault(p => p.Id == playerId);

    /// <summary>Свойство комнаты как T (<see cref="SDK.Properties.Get{T}"/>).</summary>
    public T Get<T>(string key, T defaultValue = default!) => Properties.Get(key, defaultValue);

    // ---------------------------------------------------------------- события

    /// <summary>Что-то в комнате изменилось (игроки, владелец, статус, любые свойства).</summary>
    public event Action? Changed;

    public event Action<RoomPlayer>? PlayerJoined;
    public event Action<RoomPlayer>? PlayerLeft;

    /// <summary>Изменилось свойство: (игрок или null для свойства комнаты, ключ).</summary>
    public event Action<RoomPlayer?, string>? PropertyChanged;

    /// <summary>Сообщение игрока (<see cref="SendMessage"/>, <see cref="Stream"/>), включая свои.</summary>
    public event Action<RoomMessage>? MessageReceived;

    /// <summary>
    /// Игрок больше не в комнате: "left" (вышел сам), "kicked", "room_deleted", "removed" или "logged_out".
    /// </summary>
    public event Action<string>? Left;

    // ---------------------------------------------------------------- состояние

    /// <summary>
    /// Событие для GUM: value-число — изменить свойство на это число, иначе — задать значение.
    /// Чьё свойство, решает шаблон: объявлено как свойство комнаты — комнаты, иначе — текущего игрока.
    /// GUM проверяет правила (кто может менять, min/max, шаг, ресурс) и рассылает результат всем; когда метод
    /// вернул true, новое значение уже видно в <see cref="Properties"/> / <see cref="RoomPlayer.Properties"/>.
    /// <code>
    /// await room.SendEvent("money", -10);    // money -= 10
    /// await room.SendEvent("ready", true);   // ready = true
    /// </code>
    /// </summary>
    public Task<bool> SendEvent(string key, object? value, CancellationToken cancellationToken = default) =>
        PropertyValue.AsNumber(value) is { } delta
            ? Change("auto", null, new Dictionary<string, decimal> { [key] = delta }, cancellationToken)
            : Change("auto", new Dictionary<string, string?> { [key] = PropertyValue.Format(value) }, null,
                cancellationToken);

    /// <summary>Задаёт свойство комнаты (null — удалить). По умолчанию — только владелец.</summary>
    public Task<bool> Set(string key, object? value, CancellationToken cancellationToken = default) =>
        Change("room", new Dictionary<string, string?> { [key] = PropertyValue.Format(value) }, null,
            cancellationToken);

    /// <summary>Задаёт несколько свойств комнаты одним изменением (все видят их одновременно).</summary>
    public Task<bool> Set(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default) =>
        Change("room", values.ToDictionary(v => v.Key, v => PropertyValue.Format(v.Value)), null, cancellationToken);

    /// <summary>Изменяет числовое свойство комнаты на delta.</summary>
    public Task<bool> Add(string key, decimal delta, CancellationToken cancellationToken = default) =>
        Change("room", null, new Dictionary<string, decimal> { [key] = delta }, cancellationToken);

    internal async Task<bool> Change(string target, Dictionary<string, string?>? set, Dictionary<string, decimal>? add,
        CancellationToken ct)
    {
        if (!EnsureActive())
            return false;
        var sequence = await gum.Realtime.ChangeState(Id, target, set, add, ct).ConfigureAwait(false);
        if (sequence is null)
            return false;
        await WaitApplied(sequence.Value, ct).ConfigureAwait(false);
        return true;
    }

    // ---------------------------------------------------------------- сообщения

    /// <summary>
    /// Сообщение игрокам комнаты (чат, эмоция, действие): to = null — всем, включая себя. Доставка гарантирована
    /// (после обрыва связи пропущенное придёт). GUM не проверяет его содержимое — для состояния игры
    /// используйте <see cref="SendEvent"/>.
    /// </summary>
    public Task<bool> SendMessage(string type, object? data = null, RoomPlayer? to = null,
        CancellationToken cancellationToken = default) =>
        EnsureActive()
            ? gum.Realtime.Send(Id, type, data, DeliveryMode.Reliable,
                to is null ? EventTarget.All : EventTarget.Player(to.Id), null, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Частое обновление (позиция, прицел) остальным игрокам: без сохранения и повтора, устаревшие значения
    /// отбрасываются — получатели видят последнее.
    /// </summary>
    public Task<bool> Stream(string type, object? data, CancellationToken cancellationToken = default) =>
        EnsureActive()
            ? gum.Realtime.Send(Id, type, data, DeliveryMode.Sequenced, EventTarget.Others, type, cancellationToken)
            : Task.FromResult(false);

    // ---------------------------------------------------------------- управление

    /// <summary>Выйти из комнаты. Ушёл владелец — владельцем станет следующий игрок; пустая комната удаляется.</summary>
    public async Task<bool> Leave(CancellationToken cancellationToken = default)
    {
        if (!active)
            return true;
        var ok = await gum.LeaveRoom(this, cancellationToken).ConfigureAwait(false);
        if (ok || gum.LastError?.Is(GUMErrorCodes.RoomNotFound) == true
               || gum.LastError?.Is(GUMErrorCodes.PlayerNotFound) == true)
        {
            gum.Dispatch(() => MarkLeft("left"));
            return true;
        }

        return false;
    }

    /// <summary>Закрыть комнату для новых игроков (владелец).</summary>
    public Task<bool> Close(CancellationToken cancellationToken = default) =>
        gum.RoomAction(this, HttpMethod.Post, "close", cancellationToken);

    /// <summary>Удалить комнату (владелец).</summary>
    public Task<bool> Delete(CancellationToken cancellationToken = default) =>
        gum.RoomAction(this, HttpMethod.Delete, null, cancellationToken);

    /// <summary>Исключить игрока (владелец).</summary>
    public Task<bool> Kick(RoomPlayer player, CancellationToken cancellationToken = default) =>
        gum.RoomAction(this, HttpMethod.Delete, $"players/{player.Id}", cancellationToken);

    /// <summary>Перечитать комнату с сервера (обычно не нужно: SDK делает это сам, если потерял историю).</summary>
    public Task<bool> Reload(CancellationToken cancellationToken = default) => gum.ReloadRoom(this, cancellationToken);

    public override string ToString() => $"{Name} ({Players.Count}/{MaxPlayers})";

    // ---------------------------------------------------------------- применение изменений (поток событий SDK)

    private bool EnsureActive()
    {
        if (active)
            return true;
        gum.ReportError(new GUMError(0, GUMErrorCodes.NotInRoom, "The player is no longer in this room"));
        return false;
    }

    /// <summary>Снимок комнаты (вход, перечитывание): заменяет состояние, события до его номера не применяются.</summary>
    internal void Load(RoomWire snapshot)
    {
        lock (gate)
        {
            Name = snapshot.Name;
            Type = snapshot.Type;
            Status = snapshot.Status;
            MaxPlayers = snapshot.MaxPlayers;
            IsPrivate = snapshot.IsPrivate;
            IsMatchRoom = snapshot.IsMatchRoom;
            OwnerId = snapshot.OwnerId;
            Properties = new Properties(snapshot.Properties);
            players = snapshot.Players.Select(p => Update(FindPlayer(p.PlayerId), p)).ToList();
            MarkOwner();
            applied = Math.Max(applied, snapshot.Sequence);
        }

        CompleteWaiters();
        Raise(Changed);
    }

    /// <summary>Событие комнаты из realtime: системные (gum.*) меняют состояние, остальные — сообщения игроков.</summary>
    internal void Apply(RealtimeEvent e)
    {
        if (!active)
            return;
        if (!e.Type.StartsWith("gum.", StringComparison.Ordinal))
        {
            Raise(MessageReceived, new RoomMessage
            {
                Type = e.Type,
                SenderId = e.SenderPlayerId,
                Sender = FindPlayer(e.SenderPlayerId),
                Data = e.Data,
                CreatedAt = e.CreatedAt
            });
            Advance(e.Sequence);
            return;
        }

        // Снимок уже содержит это изменение.
        if (e.Sequence is { } sequence && sequence <= Volatile.Read(ref applied))
            return;

        var data = e.Data;
        switch (e.Type)
        {
            case "gum.state":
                ApplyState(data);
                break;
            case "gum.player.joined":
                if (data.TryGetProperty("player", out var playerData))
                {
                    var wire = playerData.Deserialize<RoomPlayerWire>(GUMHttp.JsonOptions);
                    if (wire is not null)
                        ApplyJoined(wire);
                }

                ApplyRoom(data);
                break;
            case "gum.player.left":
                if (Guid.TryParse(Json.Str(data, "playerId"), out var leftId))
                    ApplyLeft(leftId, Json.Str(data, "reason") ?? "left");
                ApplyRoom(data);
                break;
            case "gum.room.changed":
                ApplyRoom(data);
                break;
        }

        Advance(e.Sequence);
        Raise(Changed);
    }

    private void ApplyState(JsonElement data)
    {
        if (!data.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return;
        var changes = new Dictionary<string, string?>();
        foreach (var property in properties.EnumerateObject())
            changes[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;

        RoomPlayer? player = null;
        if (Guid.TryParse(Json.Str(data, "playerId"), out var playerId))
        {
            player = FindPlayer(playerId);
            if (player is null)
                return;
            player.Properties = player.Properties.With(changes);
        }
        else
            Properties = Properties.With(changes);

        foreach (var key in changes.Keys)
            Raise(PropertyChanged, player, key);
    }

    private void ApplyJoined(RoomPlayerWire wire)
    {
        RoomPlayer player;
        bool added;
        lock (gate)
        {
            var existing = FindPlayer(wire.PlayerId);
            added = existing is null;
            player = Update(existing, wire);
            if (added)
                players = players.Append(player).ToList();
        }

        if (added)
            Raise(PlayerJoined, player);
    }

    private void ApplyLeft(Guid playerId, string reason)
    {
        RoomPlayer? player;
        lock (gate)
        {
            player = FindPlayer(playerId);
            if (player is not null)
                players = players.Where(p => p.Id != playerId).ToList();
        }

        if (player is not null)
            Raise(PlayerLeft, player);
        if (playerId == gum.PlayerId)
            MarkLeft(reason == "left" ? "left" : reason);
    }

    private void ApplyRoom(JsonElement data)
    {
        if (Json.Str(data, "status") is { } status && Enum.TryParse<RoomStatus>(status, out var parsed))
            Status = parsed;
        if (Guid.TryParse(Json.Str(data, "ownerId"), out var ownerId))
        {
            OwnerId = ownerId;
            MarkOwner();
        }
    }

    /// <summary>Игрок больше не в комнате (вызывается один раз).</summary>
    internal void MarkLeft(string reason)
    {
        if (!active)
            return;
        active = false;
        gum.ForgetRoom(this);
        CompleteWaiters(all: true);
        Raise(Left, reason);
    }

    private void MarkOwner()
    {
        foreach (var player in players)
            player.IsOwner = player.Id == OwnerId;
    }

    private RoomPlayer Update(RoomPlayer? player, RoomPlayerWire wire)
    {
        player ??= new RoomPlayer(this, wire.PlayerId, wire.PlayerId == gum.PlayerId);
        player.Name = wire.DisplayName;
        player.AvatarUrl = wire.AvatarUrl;
        player.JoinedAt = wire.JoinedAt;
        player.Properties = new Properties(wire.Properties);
        return player;
    }

    private void Advance(long? sequence)
    {
        if (sequence is null)
            return;
        lock (gate)
            applied = Math.Max(applied, sequence.Value);
        CompleteWaiters();
    }

    /// <summary>Ждёт, пока изменение с этим номером дойдёт до модели (не дольше таймаута SDK).</summary>
    private async Task WaitApplied(long sequence, CancellationToken ct)
    {
        TaskCompletionSource<bool> done;
        lock (gate)
        {
            if (applied >= sequence || !active)
                return;
            done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((sequence, done));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(gum.Options.Timeout);
        using (timeout.Token.Register(() => done.TrySetResult(false)))
            await done.Task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private void CompleteWaiters(bool all = false)
    {
        List<TaskCompletionSource<bool>> ready;
        lock (gate)
        {
            ready = waiters.Where(w => all || w.Sequence <= applied).Select(w => w.Done).ToList();
            waiters.RemoveAll(w => all || w.Sequence <= applied);
        }

        foreach (var done in ready)
            done.TrySetResult(true);
    }

    private void Raise(Action? handler) => gum.SafeInvoke(() => handler?.Invoke());
    private void Raise<T>(Action<T>? handler, T value) => gum.SafeInvoke(() => handler?.Invoke(value));
    private void Raise<T1, T2>(Action<T1, T2>? handler, T1 a, T2 b) => gum.SafeInvoke(() => handler?.Invoke(a, b));
}

/// <summary>Игрок в комнате. Его <see cref="Properties"/> обновляются сами.</summary>
public sealed class RoomPlayer
{
    private readonly Room room;

    internal RoomPlayer(Room room, Guid id, bool isMe)
    {
        this.room = room;
        Id = id;
        IsMe = isMe;
    }

    internal static RoomPlayer Missing(Room room, Guid id) => new(room, id, true);

    public Guid Id { get; }
    public string Name { get; internal set; } = "";
    public string? AvatarUrl { get; internal set; }
    public DateTimeOffset JoinedAt { get; internal set; }
    public bool IsOwner { get; internal set; }
    /// <summary>Это текущий игрок.</summary>
    public bool IsMe { get; }

    /// <summary>Свойства игрока в этой комнате (деньги, счёт, готовность …).</summary>
    public Properties Properties { get; internal set; } = Properties.Empty;

    public T Get<T>(string key, T defaultValue = default!) => Properties.Get(key, defaultValue);

    /// <summary>
    /// Событие для свойства этого игрока: число — изменить на него, иначе — задать значение
    /// (например, урон другому игроку: <c>enemy.SendEvent("hp", -10)</c>, если шаблон это разрешает).
    /// </summary>
    public Task<bool> SendEvent(string key, object? value, CancellationToken cancellationToken = default) =>
        PropertyValue.AsNumber(value) is { } delta
            ? Add(key, delta, cancellationToken)
            : Set(key, value, cancellationToken);

    /// <summary>Задаёт свойство игрока (null — удалить). По умолчанию — только сам игрок.</summary>
    public Task<bool> Set(string key, object? value, CancellationToken cancellationToken = default) =>
        room.Change(Id.ToString(), new Dictionary<string, string?> { [key] = PropertyValue.Format(value) }, null,
            cancellationToken);

    /// <summary>Задаёт несколько свойств игрока одним изменением.</summary>
    public Task<bool> Set(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default) =>
        room.Change(Id.ToString(), values.ToDictionary(v => v.Key, v => PropertyValue.Format(v.Value)), null,
            cancellationToken);

    /// <summary>Изменяет числовое свойство игрока на delta.</summary>
    public Task<bool> Add(string key, decimal delta, CancellationToken cancellationToken = default) =>
        room.Change(Id.ToString(), null, new Dictionary<string, decimal> { [key] = delta }, cancellationToken);

    public override string ToString() => Name;
}
