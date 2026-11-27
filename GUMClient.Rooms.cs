using GUM.SDK.Internal;

namespace GUM.SDK;

public sealed partial class GUMClient
{
    private const string RoomsPath = "api/rooms";
    private readonly object roomsGate = new();
    private readonly Dictionary<Guid, Room> rooms = new();

    /// <summary>Комнаты, в которых игрок сейчас находится (вошёл в этом запуске).</summary>
    public IReadOnlyList<Room> Rooms
    {
        get
        {
            lock (roomsGate)
                return rooms.Values.ToList();
        }
    }

    /// <summary>
    /// Открытые комнаты проекта (новые первыми, до 100). type — только комнаты этого типа (код шаблона);
    /// includeFull — показать и заполненные.
    /// </summary>
    public async Task<IReadOnlyList<RoomInfo>?> GetRooms(string? type = null, string? search = null,
        bool includeFull = false, CancellationToken cancellationToken = default)
    {
        var open = await Call<PageWire<RoomInfo>>(HttpMethod.Get,
            GUMHttp.Query(RoomsPath, ("pageSize", 100), ("type", type), ("search", search)), null, cancellationToken)
            .ConfigureAwait(false);
        if (open is null || !includeFull)
            return open?.Items;
        var full = await Call<PageWire<RoomInfo>>(HttpMethod.Get,
            GUMHttp.Query(RoomsPath, ("pageSize", 100), ("type", type), ("search", search), ("status", "Full")), null,
            cancellationToken).ConfigureAwait(false);
        return full is null ? null : open.Items.Concat(full.Items).OrderByDescending(r => r.CreatedAt).ToList();
    }

    /// <summary>Комнаты, в которых состоит игрок (в том числе с прошлых запусков) — чтобы вернуться в них.</summary>
    public async Task<IReadOnlyList<RoomInfo>?> GetMyRooms(CancellationToken cancellationToken = default) =>
        await Call<List<RoomInfo>>(HttpMethod.Get, $"{RoomsPath}/me", null, cancellationToken).ConfigureAwait(false);

    /// <summary>Типы комнат проекта (шаблоны из панели) и их правила.</summary>
    public async Task<IReadOnlyList<RoomType>?> GetRoomTypes(CancellationToken cancellationToken = default) =>
        await Call<List<RoomType>>(HttpMethod.Get, $"{RoomsPath}/templates", null, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Создаёт комнату без шаблона и входит в неё владельцем. password — приватная комната.</summary>
    public Task<Room?> CreateRoom(string name, int maxPlayers, string? password = null,
        CancellationToken cancellationToken = default) =>
        OpenRoom(Call<RoomWire>(HttpMethod.Post, RoomsPath,
            new { name, maxPlayers, isPrivate = password is not null, password }, cancellationToken), cancellationToken);

    /// <summary>
    /// Создаёт комнату типа type (шаблон из панели: размер, правила свойств и их начальные значения) и входит
    /// в неё владельцем.
    /// </summary>
    public Task<Room?> CreateRoom(string name, string type, string? password = null,
        CancellationToken cancellationToken = default) =>
        OpenRoom(Call<RoomWire>(HttpMethod.Post, RoomsPath,
                new { name, template = type, isPrivate = password is not null, password }, cancellationToken),
            cancellationToken);

    /// <summary>Входит в комнату по Id (повторный вход безопасен — так можно вернуться в комнату).</summary>
    public Task<Room?> JoinRoom(Guid roomId, string? password = null, CancellationToken cancellationToken = default) =>
        OpenRoom(Call<RoomWire>(HttpMethod.Post, $"{RoomsPath}/{roomId}/join", new { password }, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Быстрый вход в комнату типа type: первая открытая комната этого типа, а если её нет — новая.
    /// Если тип настроен в панели как очередь (Queue), выполняется подбор игроков — как <see cref="FindMatch"/>.
    /// </summary>
    public async Task<Room?> JoinRoom(string type, CancellationToken cancellationToken = default)
    {
        var list = await GetRooms(type, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (list is null)
            return null;
        foreach (var info in list.Where(r => r.CanJoin && !r.IsPrivate))
        {
            var joined = await JoinRoom(info.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (joined is not null)
                return joined;
            // Комнату заняли или закрыли, пока мы входили, — пробуем следующую.
            if (LastError?.Code is not (GUMErrorCodes.RoomFull or GUMErrorCodes.RoomClosed or GUMErrorCodes.RoomNotFound))
                return null;
        }

        var created = await CreateRoom($"{Player?.Name ?? "Player"}'s {type}", type, null, cancellationToken)
            .ConfigureAwait(false);
        if (created is null && LastError?.Is(GUMErrorCodes.TemplateIsForMatchmaking) == true)
            return await FindMatch(type, null, cancellationToken).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Снимок комнаты → живая модель: регистрируем комнату, подписываемся на её события с номера снимка
    /// (сервер пришлёт ровно то, что изменилось после него).
    /// </summary>
    private async Task<Room?> OpenRoom(Task<RoomWire?> request, CancellationToken ct)
    {
        var snapshot = await request.ConfigureAwait(false);
        if (snapshot is null)
            return null;

        Room room;
        lock (roomsGate)
        {
            if (rooms.TryGetValue(snapshot.Id, out var existing))
            {
                room = existing;
                Dispatch(() => existing.Load(snapshot));
                return room;
            }

            room = new Room(this, snapshot);
            rooms[room.Id] = room;
        }

        if (!await Realtime.Connect(ct).ConfigureAwait(false)
            || !await Realtime.Join(room.Id, snapshot.Sequence, ct).ConfigureAwait(false))
        {
            lock (roomsGate)
                rooms.Remove(room.Id);
            return null;
        }

        ClearError();
        return room;
    }

    internal async Task<bool> LeaveRoom(Room room, CancellationToken ct)
    {
        var ok = await Call(HttpMethod.Post, $"{RoomsPath}/{room.Id}/leave", null, ct).ConfigureAwait(false);
        if (ok)
            await Realtime.Leave(room.Id, ct).ConfigureAwait(false);
        return ok;
    }

    /// <summary>Действие владельца (close, delete, kick). Результат придёт событием комнаты.</summary>
    internal Task<bool> RoomAction(Room room, HttpMethod method, string? action, CancellationToken ct) =>
        method == HttpMethod.Delete && action is null
            ? Call(HttpMethod.Delete, $"{RoomsPath}/{room.Id}", null, ct)
            : CallIgnoringBody(method, $"{RoomsPath}/{room.Id}/{action}", ct);

    private async Task<bool> CallIgnoringBody(HttpMethod method, string path, CancellationToken ct) =>
        await Call<RoomWire>(method, path, null, ct).ConfigureAwait(false) is not null;

    internal async Task<bool> ReloadRoom(Room room, CancellationToken ct)
    {
        var snapshot = await Call<RoomWire>(HttpMethod.Get, $"{RoomsPath}/{room.Id}", null, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            if (LastError?.Is(GUMErrorCodes.RoomNotFound) == true)
                Dispatch(() => room.MarkLeft("room_deleted"));
            return false;
        }

        Dispatch(() =>
        {
            if (snapshot.Players.All(p => p.PlayerId != PlayerId))
                room.MarkLeft("removed");
            else
                room.Load(snapshot);
        });
        return true;
    }

    internal void ForgetRoom(Room room)
    {
        lock (roomsGate)
        {
            if (rooms.TryGetValue(room.Id, out var current) && current == room)
                rooms.Remove(room.Id);
        }
    }

    private void LeaveAllRooms(string reason)
    {
        foreach (var room in Rooms)
            Dispatch(() => room.MarkLeft(reason));
    }

    private Room? FindRoom(Guid roomId)
    {
        lock (roomsGate)
            return rooms.GetValueOrDefault(roomId);
    }

    private void OnRealtimeEvent(RealtimeEvent e)
    {
        if (FindRoom(e.RoomId) is { } room)
            Dispatch(() => room.Apply(e));
    }

    private void OnRealtimeLeft(Guid roomId, string reason)
    {
        if (FindRoom(roomId) is { } room)
            Dispatch(() => room.MarkLeft(reason == "removed_from_room" ? "removed" : reason));
    }

    /// <summary>Часть истории комнаты удалена на сервере — перечитываем снимок.</summary>
    private void OnReplayUnavailable(Guid roomId)
    {
        if (FindRoom(roomId) is { } room)
            _ = ReloadRoom(room, CancellationToken.None);
    }

    // ---------------------------------------------------------------- подбор игроков

    /// <summary>
    /// Подбор игроков в очередь queue (тип комнаты с режимом Queue в панели). SDK сам встаёт в очередь,
    /// подтверждает готовность и ждёт, пока GUM создаст комнату группы; если группа распалась (кто-то
    /// отказался или не успел), поиск продолжается. onState — для экрана ожидания. Отмена — через
    /// cancellationToken: заявка снимается. null — ошибка или истекло время ожидания очереди (LastError).
    /// </summary>
    public async Task<Room?> FindMatch(string queue, Action<MatchState>? onState = null,
        CancellationToken cancellationToken = default)
    {
        var joined = false;
        MatchState? reported = null;
        var confirmed = new HashSet<Guid>();
        void Report(MatchState state)
        {
            if (reported == state)
                return;
            reported = state;
            if (onState is not null)
                Dispatch(() => onState(state));
        }

        try
        {
            while (true)
            {
                var status = await Call<MatchmakingStatusWire>(HttpMethod.Get, "api/matchmaking/status", null,
                    cancellationToken).ConfigureAwait(false);
                if (status is null)
                    return null;

                if (!joined)
                {
                    // Начало: продолжаем свою заявку в эту очередь (например, после перезапуска) или встаём заново.
                    var sameQueue = string.Equals(status.Ticket?.QueueName, queue, StringComparison.OrdinalIgnoreCase);
                    if (!(status.HasActiveTicket && sameQueue))
                    {
                        if (status.HasActiveTicket)
                            await CancelMatchmaking().ConfigureAwait(false);
                        if (!await JoinQueue(queue, cancellationToken).ConfigureAwait(false))
                            return null;
                        Report(MatchState.Searching);
                    }

                    joined = true;
                }
                else
                {
                    var match = status.Match;
                    switch (status.State)
                    {
                        case MatchmakingWireState.Searching:
                            Report(MatchState.Searching);
                            break;
                        case MatchmakingWireState.Matched when match is not null:
                            Report(MatchState.Found);
                            if (confirmed.Add(match.Id))
                                await Call<MatchWire>(HttpMethod.Post, $"api/matchmaking/matches/{match.Id}/ready",
                                    null, cancellationToken).ConfigureAwait(false);
                            break;
                        case MatchmakingWireState.Ready when match is not null:
                            Report(MatchState.Starting);
                            return await WaitMatchRoom(match.RoomId ?? match.Id, cancellationToken)
                                .ConfigureAwait(false);
                        case MatchmakingWireState.Expired when reported == MatchState.Searching:
                            ReportError(new GUMError(408, GUMErrorCodes.MatchmakingTimeout,
                                $"No players found in queue '{queue}' in time"));
                            return null;
                        default:
                            // Группа распалась (кто-то отказался или не подтвердил) — снова в очередь.
                            if (!await JoinQueue(queue, cancellationToken).ConfigureAwait(false))
                                return null;
                            Report(MatchState.Searching);
                            break;
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Поиск отменён игрой — снимаем заявку (или отказываемся от найденной группы).
            await CancelMatchmaking().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<bool> JoinQueue(string queue, CancellationToken ct)
    {
        var queues = await Call<List<QueueWire>>(HttpMethod.Get, "api/matchmaking/queues", null, ct)
            .ConfigureAwait(false);
        if (queues is null)
            return false;
        var found = queues.FirstOrDefault(q => string.Equals(q.Name, queue, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            ReportError(new GUMError(404, GUMErrorCodes.QueueNotFound, $"Queue '{queue}' not found"));
            return false;
        }

        if (await Call<TicketWire>(HttpMethod.Post, $"api/matchmaking/queues/{found.Id}/join", null, ct)
                .ConfigureAwait(false) is not null)
            return true;
        // Заявка уже есть (например, после перезапуска) — продолжаем с ней.
        return LastError?.Is(GUMErrorCodes.AlreadyInMatchmaking) == true;
    }

    private async Task CancelMatchmaking()
    {
        var status = await Call<MatchmakingStatusWire>(HttpMethod.Get, "api/matchmaking/status", null,
            CancellationToken.None).ConfigureAwait(false);
        if (status is not { HasActiveTicket: true })
            return;
        if (status.State == MatchmakingWireState.Matched && status.Match is not null)
            await Call<MatchWire>(HttpMethod.Post, $"api/matchmaking/matches/{status.Match.Id}/cancel", null,
                CancellationToken.None).ConfigureAwait(false);
        else
            await Call<MatchmakingStatusWire>(HttpMethod.Post, "api/matchmaking/leave", null, CancellationToken.None)
                .ConfigureAwait(false);
    }

    /// <summary>Комнату готовой группы создаёт сервер через секунду-две после Ready.</summary>
    private async Task<Room?> WaitMatchRoom(Guid roomId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            var room = await JoinRoom(roomId, null, ct).ConfigureAwait(false);
            if (room is not null || LastError?.Is(GUMErrorCodes.RoomNotFound) != true
                                 || DateTimeOffset.UtcNow >= deadline)
                return room;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
    }
}
