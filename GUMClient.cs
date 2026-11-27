using System.Runtime.CompilerServices;
using GUM.SDK.Internal;

namespace GUM.SDK;

/// <summary>
/// Клиент GUM для игры. Всё, что нужно игре, — методы этого объекта и объектов <see cref="Room"/>:
/// <code>
/// var gum = new GUMClient("http://localhost:3000", "gum_...");
/// await gum.Login();                              // тот же игрок, что и в прошлый запуск
/// var room = await gum.JoinRoom("duel");          // комната (или подбор, если тип — очередь)
/// await room.SendEvent("money", -10);             // GUM проверит правила и сообщит всем
/// ui.Money = room.Me.Get&lt;int&gt;("money");
/// </code>
/// SDK сам хранит сессию, обновляет токены, держит соединение для событий в реальном времени,
/// переподключается и догоняет пропущенное. Методы не бросают исключений из-за сети или ответа сервера:
/// при ошибке они возвращают null / false, причина — в <see cref="GUMClientBase.LastError"/>
/// (исключение — только отмена через CancellationToken).
/// </summary>
public sealed partial class GUMClient : GUMClientBase
{
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private readonly SessionStore store;
    private Session? session;

    public GUMClient(string url, string projectKey) : this(new GUMOptions { Url = url, ProjectKey = projectKey })
    {
    }

    public GUMClient(GUMOptions options)
        : base(new GUMHttp(options.Url, options.Timeout, options.HttpHandler), options.Logger)
    {
        Options = options;
        store = new SessionStore(options);
        Realtime = new RealtimeClient(this, options);
        Realtime.EventReceived += OnRealtimeEvent;
        Realtime.RoomLeft += OnRealtimeLeft;
        Realtime.ReplayUnavailable += OnReplayUnavailable;
        Realtime.StateChanged += state => Dispatch(() => ConnectionChanged?.Invoke(state));
    }

    internal GUMOptions Options { get; }
    internal RealtimeClient Realtime { get; }

    // ---------------------------------------------------------------- игрок

    /// <summary>Текущий игрок; null — вход не выполнен.</summary>
    public Player? Player => Volatile.Read(ref session)?.Player;

    public bool IsLoggedIn => Volatile.Read(ref session) is not null;

    internal Guid PlayerId => Player?.Id ?? Guid.Empty;

    /// <summary>
    /// Сессия завершена: <see cref="Logout"/>, бан или отозванный вход. Покажите экран входа.
    /// </summary>
    public event Action? LoggedOut;

    /// <summary>
    /// Вход: восстанавливает сессию прошлого запуска, а если её нет — входит гостем этого устройства
    /// (тот же игрок при каждом запуске). Повторный вызов при активной сессии ничего не делает.
    /// </summary>
    public async Task<bool> Login(CancellationToken cancellationToken = default, string customDeviceId)
    {
        if (IsLoggedIn)
            return true;

        if (store.RefreshToken is { } saved)
        {
            var restored = await Authenticate("api/auth/refresh", new { refreshToken = saved }, withProjectKey: false,
                cancellationToken).ConfigureAwait(false);
            if (restored)
                return true;
            // Нет связи — не создаём нового гостя: игрок вернётся в свой аккаунт, когда связь появится.
            if (LastError is { } error && (error.IsNetworkError || error.StatusCode >= 500))
                return false;
            store.SetRefreshToken(null);
        }

        return await Authenticate("api/auth/guest", new { deviceId = customDeviceId }, withProjectKey: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Вход по email и паролю (после <see cref="Register"/>, в том числе на другом устройстве).</summary>
    public Task<bool> Login(string email, string password, CancellationToken cancellationToken = default) =>
        Authenticate("api/auth/login", new { email, password }, withProjectKey: true, cancellationToken);

    /// <summary>Привязывает email и пароль к текущему гостю: игрок тот же, но теперь может войти где угодно.</summary>
    public async Task<bool> Register(string email, string password, CancellationToken cancellationToken = default) =>
        UpdatePlayer(await Call<PlayerWire>(HttpMethod.Post, "api/auth/register", new { email, password },
            cancellationToken).ConfigureAwait(false));

    /// <summary>Меняет имя и/или аватар (null — не менять, "" в avatarUrl — убрать).</summary>
    public async Task<bool> UpdateProfile(string? name = null, string? avatarUrl = null,
        CancellationToken cancellationToken = default) =>
        UpdatePlayer(await Call<PlayerWire>(HttpMethod.Patch, "api/players/me",
            new { displayName = name, avatarUrl }, cancellationToken).ConfigureAwait(false));

    /// <summary>Выход (everywhere — на всех устройствах). Следующий <see cref="Login(CancellationToken)"/> войдёт гостем.</summary>
    public async Task<bool> Logout(bool everywhere = false, CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn)
            return true;
        var ok = everywhere
            ? await Call(HttpMethod.Delete, "api/sessions", null, cancellationToken).ConfigureAwait(false)
            : await Call(HttpMethod.Post, "api/auth/logout", null, cancellationToken).ConfigureAwait(false);
        EndSession();
        return ok;
    }

    // ---------------------------------------------------------------- связь

    /// <summary>Состояние соединения для событий в реальном времени (SDK управляет им сам).</summary>
    public ConnectionState Connection => Realtime.State;

    public event Action<ConnectionState>? ConnectionChanged;

    /// <summary>Отвечает ли каждый сервис платформы (gateway /health/…).</summary>
    public async Task<IReadOnlyDictionary<GUMService, bool>> CheckServices(
        CancellationToken cancellationToken = default)
    {
        var services = (GUMService[])Enum.GetValues(typeof(GUMService));
        var reachable = await Task.WhenAll(services.Select(s => Http.IsReachable(s, cancellationToken)))
            .ConfigureAwait(false);
        var result = new Dictionary<GUMService, bool>();
        for (var i = 0; i < services.Length; i++)
            result[services[i]] = reachable[i];
        return result;
    }

    // ---------------------------------------------------------------- события и потоки

    /// <summary>Выполняет действие в потоке событий игры (<see cref="GUMOptions.CallbackContext"/>).</summary>
    internal void Dispatch(Action action)
    {
        var context = Options.CallbackContext;
        if (context is null || SynchronizationContext.Current == context)
            SafeInvoke(action);
        else
            context.Post(_ => SafeInvoke(action), null);
    }

    internal void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Options.Logger?.Invoke($"[GUM] Event handler failed: {e}");
        }
    }

    private protected override void RaiseError(GUMError error) => Dispatch(() => base.RaiseError(error));

    internal void ReportError(GUMError error, [CallerMemberName] string operation = "") => Fail(error, operation);

    internal void ClearLastError() => ClearError();

    // ---------------------------------------------------------------- запросы от имени игрока

    internal async Task<T?> Call<T>(HttpMethod method, string path, object? body, CancellationToken ct,
        [CallerMemberName] string operation = "") where T : class =>
        Complete(await SendAuthorized<T>(method, path, body, ct).ConfigureAwait(false), operation);

    internal async Task<bool> Call(HttpMethod method, string path, object? body, CancellationToken ct,
        [CallerMemberName] string operation = "") =>
        Complete(await SendAuthorized<NoContent>(method, path, body, ct).ConfigureAwait(false), operation);

    internal string? AccessToken => Volatile.Read(ref session)?.AccessToken;
    internal DateTimeOffset AccessTokenExpiresAt => Volatile.Read(ref session)?.ExpiresAt ?? default;

    /// <summary>
    /// Токен подставляется сам; истекающий обновляется заранее, а после 401 — один раз с повтором запроса.
    /// </summary>
    private async Task<GUMResponse<T>> SendAuthorized<T>(HttpMethod method, string path, object? body,
        CancellationToken ct)
    {
        var current = Volatile.Read(ref session);
        if (current is null)
            return GUMResponse<T>.Failure(new GUMError(0, GUMErrorCodes.NotAuthenticated,
                "Player is not logged in: call Login() first"));

        if (current.ExpiresAt - Options.RefreshBeforeExpiry <= DateTimeOffset.UtcNow)
        {
            var refreshError = await RefreshTokens(current.AccessToken, ct).ConfigureAwait(false);
            current = Volatile.Read(ref session);
            if (current is null)
                return GUMResponse<T>.Failure(refreshError ?? SessionEndedError());
        }

        var response = await Http.Send<T>(method, path, body, current.AccessToken, ct: ct).ConfigureAwait(false);
        if (response.Error?.StatusCode != 401)
            return response;

        var error = await RefreshTokens(current.AccessToken, ct).ConfigureAwait(false);
        var fresh = Volatile.Read(ref session);
        if (error is null && fresh is not null)
            return await Http.Send<T>(method, path, body, fresh.AccessToken, ct: ct).ConfigureAwait(false);
        return fresh is null ? GUMResponse<T>.Failure(error ?? SessionEndedError()) : response;
    }

    /// <summary>Обновляет токены (для realtime-соединения); false — не удалось.</summary>
    internal async Task<bool> RefreshSession(CancellationToken ct)
    {
        var token = AccessToken;
        if (token is null)
            return false;
        var error = await RefreshTokens(token, ct).ConfigureAwait(false);
        if (error is not null)
            Fail(error, "RefreshSession");
        return error is null;
    }

    private static GUMError SessionEndedError() =>
        new(401, GUMErrorCodes.Unauthorized, "Session has ended, log in again");

    /// <summary>
    /// Refresh Token одноразовый (ротация), поэтому обновление идёт под блокировкой; если токен уже обновил
    /// параллельный запрос, повторно не обновляем. null — успех, иначе причина.
    /// </summary>
    private async Task<GUMError?> RefreshTokens(string staleAccessToken, CancellationToken ct)
    {
        await refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref session);
            if (current is null)
                return new GUMError(0, GUMErrorCodes.NotAuthenticated, "Player is not logged in");
            if (current.AccessToken != staleAccessToken)
                return null;

            var response = await Http.Send<AuthWire>(HttpMethod.Post, "api/auth/refresh",
                new { refreshToken = current.RefreshToken }, ct: ct).ConfigureAwait(false);
            if (response.Ok && Session.From(response.Value) is { } next)
            {
                if (Interlocked.CompareExchange(ref session, next, current) != current)
                    return SessionEndedError();
                store.SetRefreshToken(next.RefreshToken);
                return null;
            }

            var error = response.Error ?? new GUMError(200, GUMErrorCodes.InvalidResponse, "Empty refresh response");
            // Токен отклонён (истёк, отозван, игрок заблокирован) — сессию не восстановить.
            if (error.StatusCode is 401 or 403)
                EndSession(current);
            return error;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<bool> Authenticate(string path, object body, bool withProjectKey, CancellationToken ct,
        [CallerMemberName] string operation = "")
    {
        await refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = await Http.Send<AuthWire>(HttpMethod.Post, path, body,
                headerName: withProjectKey ? GUMHttp.ProjectKeyHeader : null,
                headerValue: withProjectKey ? Options.ProjectKey : null, ct: ct).ConfigureAwait(false);
            if (!response.Ok)
            {
                Fail(response.Error!, operation);
                return false;
            }

            var next = Session.From(response.Value);
            if (next is null)
            {
                Fail(new GUMError(200, GUMErrorCodes.InvalidResponse, "Auth response has no tokens"), operation);
                return false;
            }

            var previous = Interlocked.Exchange(ref session, next);
            if (previous is not null && previous.Player.Id != next.Player.Id)
                LeaveAllRooms("logged_out");
            store.SetRefreshToken(next.RefreshToken);
            ClearError();
            return true;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private bool UpdatePlayer(PlayerWire? wire)
    {
        if (wire is null)
            return false;
        Session? current, updated;
        do
        {
            current = Volatile.Read(ref session);
            if (current is null)
                return false;
            updated = current with { Player = wire.ToPlayer() };
        } while (Interlocked.CompareExchange(ref session, updated, current) != current);

        return true;
    }

    private void EndSession(Session? expected = null)
    {
        var ended = expected is null
            ? Interlocked.Exchange(ref session, null)
            : Interlocked.CompareExchange(ref session, null, expected) == expected ? expected : null;
        if (ended is null)
            return;
        store.SetRefreshToken(null);
        _ = Realtime.Disconnect();
        LeaveAllRooms("logged_out");
        Dispatch(() => LoggedOut?.Invoke());
    }

    public override void Dispose()
    {
        Realtime.Dispose();
        base.Dispose();
        refreshLock.Dispose();
    }

    /// <summary>Сессия: профиль и токены. Неизменяемая — заменяется целиком.</summary>
    private sealed record Session(Player Player, string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt)
    {
        public static Session? From(AuthWire? auth) =>
            auth?.Player is null || string.IsNullOrEmpty(auth.AccessToken) || string.IsNullOrEmpty(auth.RefreshToken)
                ? null
                : new Session(auth.Player.ToPlayer(), auth.AccessToken!, auth.RefreshToken!, auth.AccessTokenExpiresAt);
    }
}
