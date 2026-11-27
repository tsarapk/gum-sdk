using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace GUM.SDK.Internal;

/// <summary>Гарантии доставки сообщения комнаты.</summary>
internal enum DeliveryMode
{
    /// <summary>Сохраняется на сервере (Sequence), восстанавливается после обрыва (at-least-once, без дубликатов).</summary>
    Reliable,
    /// <summary>Только подключённым, без сохранения.</summary>
    Unreliable,
    /// <summary>Только последнее значение потока; устаревшие отбрасываются.</summary>
    Sequenced
}

/// <summary>Кому адресовано сообщение.</summary>
internal sealed class EventTarget
{
    private EventTarget(string type, Guid? playerId)
    {
        Type = type;
        PlayerId = playerId;
    }

    public static EventTarget All { get; } = new("all", null);
    public static EventTarget Others { get; } = new("others", null);
    public static EventTarget Player(Guid playerId) => new("player", playerId);

    public string Type { get; }
    public Guid? PlayerId { get; }
}

/// <summary>Событие комнаты из realtime: системное (gum.*) или сообщение игрока.</summary>
internal sealed class RealtimeEvent
{
    public Guid RoomId { get; set; }
    /// <summary>Номер Reliable-события в комнате; у Unreliable/Sequenced — null.</summary>
    public long? Sequence { get; set; }
    public Guid SenderPlayerId { get; set; }
    public string Type { get; set; } = "";
    public DeliveryMode Delivery { get; set; }
    public string? Stream { get; set; }
    public long? StreamSequence { get; set; }
    public JsonElement Data { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// WebSocket-подключение к realtime Rooms Service (одно на клиента, на все комнаты).
/// <list type="bullet">
/// <item>подключение: JWT → одноразовый ticket (HTTP) → WebSocket /api/realtime/connect?ticket=…;</item>
/// <item>обрыв: переподключение с backoff, повторная подписка на комнаты с lastProcessedSequence (replay),
/// повторная отправка неподтверждённых Reliable-событий (тот же eventId — сервер не создаст дубликат);</item>
/// <item>до истечения access token — обновление токена и сообщение auth (соединение не рвётся);</item>
/// <item>дубликаты Reliable (Sequence ≤ обработанного) и устаревшие Sequenced отбрасываются.</item>
/// </list>
/// Обработчики событий вызываются в потоке приёма по одному, в порядке получения.
/// </summary>
internal sealed class RealtimeClient : IDisposable
{
    private static readonly Random Jitter = new();

    private readonly GUMClient client;
    private readonly GUMOptions options;
    private readonly Uri baseUri;
    private readonly object gate = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly SemaphoreSlim connectLock = new(1, 1);

    /// <summary>Комнаты, на которые подписан клиент → последний обработанный Sequence (null — ещё нет).</summary>
    private readonly Dictionary<Guid, long?> rooms = new();
    /// <summary>Последний номер Sequenced-обновления потока (комната, отправитель, поток).</summary>
    private readonly Dictionary<(Guid, Guid, string), long> streams = new();
    private readonly ConcurrentDictionary<string, Pending> requests = new();

    private ClientWebSocket? socket;
    private volatile CancellationTokenSource? lifetime;
    private long authExpiresAtTicks;
    private ConnectionState state = ConnectionState.Disconnected;

    public RealtimeClient(GUMClient client, GUMOptions options)
    {
        this.client = client;
        this.options = options;
        baseUri = new Uri(options.Url.TrimEnd('/') + "/");
    }

    /// <summary>Срок токена, которым авторизовано соединение (сообщает сервер).</summary>
    private DateTimeOffset AuthExpiresAt
    {
        get => new(Interlocked.Read(ref authExpiresAtTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref authExpiresAtTicks, value.UtcTicks);
    }

    public ConnectionState State
    {
        get
        {
            lock (gate)
                return state;
        }
    }

    public event Action<ConnectionState>? StateChanged;
    public event Action<RealtimeEvent>? EventReceived;
    public event Action<Guid>? ReplayUnavailable;
    public event Action<Guid, string>? RoomLeft;

    // ---------------------------------------------------------------- подключение

    public async Task<bool> Connect(CancellationToken ct)
    {
        await connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (lifetime is not null)
                return true; // уже подключены или переподключаемся
            var stop = new CancellationTokenSource();
            lifetime = stop;
            SetState(ConnectionState.Connecting);
            var (ws, error) = await ConnectOnce(stop.Token, ct).ConfigureAwait(false);
            if (ws is null)
            {
                lifetime = null;
                stop.Dispose();
                SetState(ConnectionState.Disconnected);
                client.ReportError(error!, "Connect");
                return false;
            }

            _ = Task.Run(() => Run(ws, stop.Token));
            return true;
        }
        finally
        {
            connectLock.Release();
        }
    }

    public async Task Disconnect()
    {
        await connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var stop = lifetime;
            lifetime = null;
            if (stop is null)
                return;
            stop.Cancel();
            ClientWebSocket? ws;
            lock (gate)
            {
                ws = socket;
                socket = null;
                rooms.Clear();
                streams.Clear();
            }

            if (ws is not null)
                await CloseQuietly(ws).ConfigureAwait(false);
            FailRequests(all: true);
            SetState(ConnectionState.Disconnected);
            stop.Dispose();
        }
        finally
        {
            connectLock.Release();
        }
    }

    /// <summary>Жизненный цикл: ждём обрыва, переподключаемся, пока не вызван Disconnect.</summary>
    private async Task Run(ClientWebSocket ws, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var closeStatus = await Receive(ws).ConfigureAwait(false);
            lock (gate)
                if (socket == ws)
                    socket = null;
            ws.Dispose();
            FailRequests(all: false);
            if (stop.IsCancellationRequested)
                return;

            SetState(ConnectionState.Reconnecting);
            for (var attempt = 0; ; attempt++)
            {
                // Истёк токен соединения — переподключаемся сразу (ticket возьмём со свежим токеном).
                var delay = attempt == 0 && closeStatus == AuthExpiredClose ? TimeSpan.Zero : Backoff(attempt);
                try
                {
                    await Task.Delay(delay, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var (next, error) = await ConnectOnce(stop, CancellationToken.None).ConfigureAwait(false);
                if (next is not null)
                {
                    ws = next;
                    break;
                }

                if (stop.IsCancellationRequested)
                    return;
                if (!client.IsLoggedIn)
                {
                    // Сессия завершена (вышли, refresh token отозван, бан): переподключаться некуда.
                    client.ReportError(error!, "Realtime");
                    _ = Disconnect();
                    return;
                }
            }
        }
    }

    /// <summary>Одно подключение: ticket → WebSocket → connected → повторные подписки → повтор Reliable.</summary>
    private async Task<(ClientWebSocket? Socket, GUMError? Error)> ConnectOnce(CancellationToken stop,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, ct);
        var ticket = await client.Call<TicketResponse>(HttpMethod.Post, "api/realtime/ticket", null, linked.Token,
            "Connect").ConfigureAwait(false);
        if (ticket?.Ticket is null)
            return (null, client.LastError ?? new GUMError(0, GUMErrorCodes.InvalidResponse, "No ticket"));

        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(options.Timeout);
            await ws.ConnectAsync(SocketUri(ticket.Ticket), timeout.Token).ConfigureAwait(false);
            var hello = await ReadMessage(ws, timeout.Token).ConfigureAwait(false);
            using var document = hello is null ? null : JsonDocument.Parse(hello);
            if (document is null || Str(document.RootElement, "op") != "connected")
                throw new WebSocketException("Server did not confirm the connection");
            AuthExpiresAt = document.RootElement.GetProperty("authExpiresAt").GetDateTimeOffset();
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or JsonException
                                      or KeyNotFoundException or FormatException)
        {
            ws.Dispose();
            if (ct.IsCancellationRequested)
                throw;
            return (null, new GUMError(0, GUMErrorCodes.NetworkError, $"Realtime connection failed: {e.Message}"));
        }

        lock (gate)
            socket = ws;
        _ = Task.Run(() => KeepAuthorized(ws, stop));

        // Подписки и неподтверждённые Reliable — в фоне, чтобы приём ответов уже работал.
        _ = Task.Run(() => Restore(ws, stop));
        SetState(ConnectionState.Connected);
        return (ws, null);
    }

    private async Task Restore(ClientWebSocket ws, CancellationToken stop)
    {
        List<KeyValuePair<Guid, long?>> joined;
        lock (gate)
            joined = rooms.ToList();
        foreach (var room in joined)
        {
            var response = await Request(id => Message.Subscribe(id, room.Key, room.Value), stop)
                .ConfigureAwait(false);
            var error = response.Error;
            if (error is not null && (error.StatusCode == 403 || error.StatusCode == 404))
            {
                lock (gate)
                    rooms.Remove(room.Key);
                RoomLeft?.Invoke(room.Key, error.Code);
            }
        }

        foreach (var pending in requests.Values.Where(p => p.Resend is not null).ToList())
            await SendRaw(ws, pending.Resend!, stop).ConfigureAwait(false);
    }

    /// <summary>До истечения токена соединения: обновить access token (если нужно) и передать его серверу.</summary>
    private async Task KeepAuthorized(ClientWebSocket ws, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested && IsCurrent(ws))
            {
                var wait = AuthExpiresAt - options.RefreshBeforeExpiry - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, stop).ConfigureAwait(false);
                if (!IsCurrent(ws))
                    return;

                if (!client.IsLoggedIn)
                    return;
                // Текущий токен сам скоро истечёт — сначала обновить (его могли уже обновить HTTP-вызовы SDK).
                if (client.AccessTokenExpiresAt - options.RefreshBeforeExpiry <= DateTimeOffset.UtcNow
                    && !await client.RefreshSession(stop).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false);
                    continue;
                }

                var accessToken = client.AccessToken;
                var response = await Request(id => Message.Auth(id, accessToken), stop).ConfigureAwait(false);
                if (response.Ok && response.Value.TryGetProperty("authExpiresAt", out var expires))
                    AuthExpiresAt = expires.GetDateTimeOffset();
                // Срок не продлился (ошибка или тот же токен) — не крутимся в цикле.
                if (AuthExpiresAt - options.RefreshBeforeExpiry <= DateTimeOffset.UtcNow)
                    await Task.Delay(TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---------------------------------------------------------------- комнаты и события

    public async Task<bool> Join(Guid roomId, long? lastProcessedSequence, CancellationToken ct)
    {
        lock (gate)
        {
            if (lastProcessedSequence is null && rooms.TryGetValue(roomId, out var known))
                lastProcessedSequence = known;
            rooms[roomId] = lastProcessedSequence;
        }

        var response = await Request(id => Message.Subscribe(id, roomId, lastProcessedSequence), ct)
            .ConfigureAwait(false);
        if (response.Ok)
            return true;
        // Связь сейчас восстанавливается — подписка выполнится сама после переподключения.
        if (response.Error!.Is(GUMErrorCodes.RealtimeNotConnected) && lifetime is not null)
            return true;
        lock (gate)
            rooms.Remove(roomId);
        client.ReportError(response.Error!, "JoinRoom");
        return false;
    }

    public async Task<bool> Leave(Guid roomId, CancellationToken ct)
    {
        lock (gate)
            rooms.Remove(roomId);
        var response = await Request(id => Message.Unsubscribe(id, roomId), ct).ConfigureAwait(false);
        // Подписки уже нет — цель достигнута.
        if (response.Ok || response.Error!.Is(GUMErrorCodes.NotSubscribed))
            return true;
        if (response.Error!.Is(GUMErrorCodes.RealtimeNotConnected))
            return true;
        client.ReportError(response.Error!, "LeaveRoom");
        return false;
    }

    public async Task<bool> Send(Guid roomId, string type, object? data, DeliveryMode delivery, EventTarget target,
        string? stream, CancellationToken ct)
    {
        if (delivery != DeliveryMode.Reliable)
        {
            // Без подтверждения: ошибка, если будет, придёт событием Error.
            var ws = Current();
            var bytes = Message.Event(NewRequestId(), roomId, null, type, data, delivery, target, stream);
            if (ws is null || !await SendRaw(ws, bytes, ct).ConfigureAwait(false))
            {
                client.ReportError(NotConnected(), "SendMessage");
                return false;
            }

            return true;
        }

        // Reliable ждёт room.event.accepted; при обрыве сообщение повторится после переподключения с тем же eventId.
        var requestId = NewRequestId();
        var message = Message.Event(requestId, roomId, Guid.NewGuid(), type, data, delivery, target, stream);
        var response = await Request(requestId, message, resend: true, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            client.ReportError(response.Error!, "SendMessage");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Изменение свойств (room.state.change). Ждёт подтверждения; при обрыве сообщение повторяется после
    /// переподключения с тем же eventId (сервер не применит его дважды). Возвращает номер события или null.
    /// </summary>
    public async Task<long?> ChangeState(Guid roomId, string target, Dictionary<string, string?>? set,
        Dictionary<string, decimal>? add, CancellationToken ct)
    {
        var requestId = NewRequestId();
        var message = Message.State(requestId, roomId, Guid.NewGuid(), target, set, add);
        var response = await Request(requestId, message, resend: true, ct).ConfigureAwait(false);
        if (!response.Ok)
        {
            client.ReportError(response.Error!, "SendEvent");
            return null;
        }

        client.ClearLastError();
        return Json.Long(response.Value, "sequence");
    }

    // ---------------------------------------------------------------- приём

    /// <summary>Читает сообщения до закрытия. Возвращает код закрытия (или null при обрыве).</summary>
    private async Task<int?> Receive(ClientWebSocket ws)
    {
        try
        {
            while (true)
            {
                var message = await ReadMessage(ws, CancellationToken.None).ConfigureAwait(false);
                if (message is null)
                    break;
                Handle(message);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }

        return (int?)ws.CloseStatus;
    }

    private void Handle(byte[] message)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(message);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        var op = Str(root, "op");
        var requestId = Str(root, "requestId");
        if (op == "room.event")
        {
            HandleEvent(root);
            return;
        }

        var hasRoomId = Guid.TryParse(Str(root, "roomId"), out var roomId);
        if (op == "room.unsubscribed" && requestId is null && hasRoomId)
        {
            // Подписку снял сервер: игрок вышел/исключён, комната удалена.
            lock (gate)
                rooms.Remove(roomId);
            Invoke(() => RoomLeft?.Invoke(roomId, Str(root, "reason") ?? "unsubscribed"));
            return;
        }

        if (op == "room.subscribed" && hasRoomId)
            OnSubscribed(roomId, root);
        if (op == "room.replay.unavailable" && hasRoomId)
            OnReplayUnavailable(roomId, root);

        if (requestId is not null && requests.TryRemove(requestId, out var pending))
            pending.Completion.TrySetResult(root);
        else if (op == "error")
            client.ReportError(ParseError(root), "Realtime");
    }

    /// <summary>Сервер подтвердил подписку: курсор комнаты не меньше её текущего Sequence.</summary>
    private void OnSubscribed(Guid roomId, JsonElement root)
    {
        if (!root.TryGetProperty("sequence", out var sequence))
            return;
        lock (gate)
        {
            if (rooms.TryGetValue(roomId, out var cursor))
                rooms[roomId] = Math.Max(cursor ?? 0, sequence.GetInt64());
        }
    }

    /// <summary>Часть истории удалена на сервере: продолжаем с текущего Sequence комнаты.</summary>
    private void OnReplayUnavailable(Guid roomId, JsonElement root)
    {
        lock (gate)
        {
            if (rooms.ContainsKey(roomId))
                rooms[roomId] = root.GetProperty("latestSequence").GetInt64();
        }

        Invoke(() => ReplayUnavailable?.Invoke(roomId));
    }

    private void HandleEvent(JsonElement root)
    {
        if (!Guid.TryParse(Str(root, "roomId"), out var roomId))
            return;
        var delivery = Str(root, "delivery") switch
        {
            "unreliable" => DeliveryMode.Unreliable,
            "sequenced" => DeliveryMode.Sequenced,
            _ => DeliveryMode.Reliable
        };
        var roomEvent = new RealtimeEvent
        {
            RoomId = roomId,
            Sequence = Long(root, "sequence"),
            SenderPlayerId = Guid.TryParse(Str(root, "senderPlayerId"), out var sender) ? sender : Guid.Empty,
            Type = Str(root, "type") ?? "",
            Delivery = delivery,
            Stream = Str(root, "stream"),
            StreamSequence = Long(root, "streamSequence"),
            Data = root.TryGetProperty("data", out var data) ? data : default,
            CreatedAt = root.TryGetProperty("createdAt", out var createdAt)
                ? createdAt.GetDateTimeOffset()
                : DateTimeOffset.UtcNow
        };

        lock (gate)
        {
            if (!rooms.TryGetValue(roomId, out var cursor))
                return; // отписались
            if (delivery == DeliveryMode.Reliable && roomEvent.Sequence <= cursor)
                return; // дубликат (at-least-once)
            if (delivery == DeliveryMode.Sequenced)
            {
                var key = (roomId, roomEvent.SenderPlayerId, roomEvent.Stream ?? "");
                if (streams.TryGetValue(key, out var last) && roomEvent.StreamSequence <= last)
                    return; // устаревшее обновление
                streams[key] = roomEvent.StreamSequence ?? 0;
            }
        }

        Invoke(() => EventReceived?.Invoke(roomEvent));

        // Курсор двигается после обработчика: событие, не дошедшее до игры, придёт снова после переподключения.
        if (roomEvent.Sequence is null)
            return;
        lock (gate)
        {
            if (rooms.TryGetValue(roomId, out var cursor) && (cursor is null || roomEvent.Sequence > cursor))
                rooms[roomId] = roomEvent.Sequence;
        }
    }

    // ---------------------------------------------------------------- запросы

    /// <summary>Запрос с ответом: buildMessage собирает сообщение с выданным requestId.</summary>
    private Task<GUMResponse<JsonElement>> Request(Func<string, byte[]> buildMessage, CancellationToken ct)
    {
        var requestId = NewRequestId();
        return Request(requestId, buildMessage(requestId), resend: false, ct);
    }

    private async Task<GUMResponse<JsonElement>> Request(string requestId, byte[] message, bool resend,
        CancellationToken ct)
    {
        var ws = Current();
        if (ws is null && !resend)
            return GUMResponse<JsonElement>.Failure(NotConnected());
        if (lifetime is null)
            return GUMResponse<JsonElement>.Failure(NotConnected());

        var pending = new Pending(resend ? message : null);
        requests[requestId] = pending;
        try
        {
            if (ws is not null)
                await SendRaw(ws, message, ct).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Timeout);
            using (timeout.Token.Register(() => pending.Completion.TrySetCanceled()))
            {
                var root = await pending.Completion.Task.ConfigureAwait(false);
                return Str(root, "op") == "error"
                    ? GUMResponse<JsonElement>.Failure(ParseError(root))
                    : GUMResponse<JsonElement>.Success(root);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return GUMResponse<JsonElement>.Failure(pending.Error ?? new GUMError(0, GUMErrorCodes.Timeout,
                $"GUM realtime did not respond in {options.Timeout.TotalSeconds:0} s"));
        }
        finally
        {
            requests.TryRemove(requestId, out _);
        }
    }

    /// <summary>Обрыв: ждущие ответа запросы завершаются ошибкой; Reliable (all = false) ждут повтора.</summary>
    private void FailRequests(bool all)
    {
        foreach (var pair in requests)
        {
            if (!all && pair.Value.Resend is not null)
                continue;
            pair.Value.Error = NotConnected();
            pair.Value.Completion.TrySetCanceled();
        }
    }

    private async Task<bool> SendRaw(ClientWebSocket ws, byte[] message, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Text, true, ct)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task<byte[]?> ReadMessage(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            stream.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        return stream.ToArray();
    }

    // ---------------------------------------------------------------- служебное

    private const int AuthExpiredClose = 4001;

    private ClientWebSocket? Current()
    {
        lock (gate)
            return socket?.State == WebSocketState.Open ? socket : null;
    }

    private bool IsCurrent(ClientWebSocket ws)
    {
        lock (gate)
            return socket == ws && ws.State == WebSocketState.Open;
    }

    private void SetState(ConnectionState value)
    {
        lock (gate)
        {
            if (state == value)
                return;
            state = value;
        }

        Invoke(() => StateChanged?.Invoke(value));
    }

    private void Invoke(Action handler)
    {
        try
        {
            handler();
        }
        catch (Exception e)
        {
            options.Logger?.Invoke($"[GUM] Realtime event handler failed: {e}");
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    private static GUMError NotConnected() =>
        new(0, GUMErrorCodes.RealtimeNotConnected, "No realtime connection to GUM (reconnecting)");

    private static GUMError ParseError(JsonElement root) => new(
        root.TryGetProperty("status", out var status) && status.TryGetInt32(out var code) ? code : 400,
        Str(root, "error") ?? GUMErrorCodes.InvalidResponse,
        Str(root, "message") ?? "Realtime error");

    /// <summary>Строковое поле JSON-объекта; нет поля или оно не строка — null.</summary>
    private static string? Str(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
            return null;
        return value.GetString();
    }

    private static long? Long(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) ? value.GetInt64() : null;

    private Uri SocketUri(string ticket)
    {
        var builder = new UriBuilder(new Uri(baseUri, "api/realtime/connect"))
        {
            Query = "ticket=" + Uri.EscapeDataString(ticket)
        };
        builder.Scheme = builder.Scheme == "https" ? "wss" : "ws";
        return builder.Uri;
    }

    private static TimeSpan Backoff(int attempt)
    {
        double jitter;
        lock (Jitter)
            jitter = 0.8 + Jitter.NextDouble() * 0.4;
        return TimeSpan.FromSeconds(Math.Min(30, 0.5 * Math.Pow(2, Math.Min(attempt, 10))) * jitter);
    }

    private static async Task CloseQuietly(ClientWebSocket ws)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            ws.Abort();
        }
    }

    public void Dispose()
    {
        lifetime?.Cancel();
        lock (gate)
            socket?.Abort();
        sendLock.Dispose();
        connectLock.Dispose();
    }

    private sealed class Pending(byte[]? resend)
    {
        public TaskCompletionSource<JsonElement> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Reliable: сообщение для повторной отправки после переподключения.</summary>
        public byte[]? Resend { get; } = resend;

        public GUMError? Error { get; set; }
    }

    private sealed class TicketResponse
    {
        public string? Ticket { get; set; }
    }

    /// <summary>Исходящие сообщения протокола.</summary>
    private static class Message
    {
        public static byte[] Subscribe(string requestId, Guid roomId, long? lastProcessedSequence) =>
            Serialize(new { op = "room.subscribe", requestId, roomId, lastProcessedSequence });

        public static byte[] Unsubscribe(string requestId, Guid roomId) =>
            Serialize(new { op = "room.unsubscribe", requestId, roomId });

        public static byte[] Auth(string requestId, string? accessToken) =>
            Serialize(new { op = "auth", requestId, accessToken });

        public static byte[] Event(string requestId, Guid roomId, Guid? eventId, string type, object? data,
            DeliveryMode delivery, EventTarget target, string? stream) =>
            Serialize(new
            {
                op = "room.event.send",
                requestId,
                roomId,
                eventId,
                type,
                target = new { type = target.Type, playerId = target.PlayerId },
                delivery = delivery.ToString().ToLowerInvariant(),
                stream,
                data
            });

        public static byte[] State(string requestId, Guid roomId, Guid eventId, string target,
            Dictionary<string, string?>? set, Dictionary<string, decimal>? add) =>
            Serialize(new { op = "room.state.change", requestId, roomId, eventId, target, set, add });

        private static byte[] Serialize(object message) => JsonSerializer.SerializeToUtf8Bytes(message, GUMHttp.JsonOptions);
    }
}
