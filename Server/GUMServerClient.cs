using System.Runtime.CompilerServices;
using GUM.SDK.Internal;

namespace GUM.SDK;

/// <summary>Настройки серверного клиента.</summary>
public sealed class GUMServerOptions
{
    /// <summary>Адрес gateway платформы.</summary>
    public string Url { get; set; } = "http://localhost:3000";

    /// <summary>
    /// Серверный ключ игрового проекта (gums_..., выпускается в панели GUM). Определяет проект: операции возможны
    /// только с игроками и ресурсами этого проекта.
    /// </summary>
    public string? ServerKey { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public Action<string>? Logger { get; set; } = message => Console.Error.WriteLine(message);
    public HttpMessageHandler? HttpHandler { get; set; }
}

/// <summary>
/// Клиент серверного API для backend игры — <b>необязательный</b>: обычной игре он не нужен, правила состояния
/// и наград выполняет сам GUM (схема шаблона комнаты). Нужен, если у игры есть свой сервер со своей логикой
/// (выдача наград по сложным правилам, модерация).
/// <b>Никогда не используйте его в клиенте игры</b>: серверный ключ даёт доступ к любому игроку проекта.
/// Методы, как и в <see cref="GUMClient"/>, возвращают null при ошибке; причина — в LastError.
/// </summary>
public sealed class GUMServerClient : GUMClientBase
{
    private readonly GUMServerOptions options;

    public GUMServerClient(GUMServerOptions options)
        : base(new GUMHttp(options.Url, options.Timeout, options.HttpHandler), options.Logger)
    {
        this.options = options;
    }

    /// <summary>Профиль игрока проекта.</summary>
    public async Task<Player?> GetPlayerProfile(Guid playerId, CancellationToken cancellationToken = default) =>
        (await Send<PlayerWire>(HttpMethod.Get, $"api/server/players/{playerId}", null, cancellationToken)
            .ConfigureAwait(false))?.ToPlayer();

    /// <summary>
    /// Блокирует игрока: все его сессии отзываются, поиск матча отменяется; остальные сервисы перестают
    /// принимать его токен не позже чем через 5 минут. Повторная блокировка безопасна.
    /// </summary>
    public async Task<Player?> BanPlayer(Guid playerId, string? reason = null,
        CancellationToken cancellationToken = default) =>
        (await Send<PlayerWire>(HttpMethod.Post, $"api/server/players/{playerId}/ban", new { reason },
            cancellationToken).ConfigureAwait(false))?.ToPlayer();

    /// <summary>Баланс ресурса игрока; null — ошибка (LastError).</summary>
    public async Task<decimal?> GetPlayerBalance(Guid playerId, string code,
        CancellationToken cancellationToken = default) =>
        (await Send<BalanceWire>(HttpMethod.Get, ResourcePath(playerId, code, "balance"), null, cancellationToken)
            .ConfigureAwait(false))?.Amount;

    /// <summary>
    /// Выдаёт ресурс игроку и возвращает баланс после операции. Передавайте уникальный referenceId
    /// (например, "match:{matchId}:reward"): повтор того же запроса не начислит ресурс второй раз.
    /// </summary>
    public Task<decimal?> CreditPlayer(Guid playerId, string code, decimal amount, string? reason = null,
        string? referenceId = null, CancellationToken cancellationToken = default) =>
        Operation(playerId, code, "credit", amount, reason, referenceId, cancellationToken);

    /// <summary>Списывает ресурс у игрока и возвращает баланс после операции. Идемпотентность — по referenceId.</summary>
    public Task<decimal?> DebitPlayer(Guid playerId, string code, decimal amount, string? reason = null,
        string? referenceId = null, CancellationToken cancellationToken = default) =>
        Operation(playerId, code, "debit", amount, reason, referenceId, cancellationToken);

    private async Task<decimal?> Operation(Guid playerId, string code, string operation, decimal amount,
        string? reason, string? referenceId, CancellationToken ct) =>
        (await Send<OperationWire>(HttpMethod.Post, ResourcePath(playerId, code, operation),
            new { amount, reason, referenceId }, ct, operation == "credit" ? "CreditPlayer" : "DebitPlayer")
            .ConfigureAwait(false))?.BalanceAfter;

    private sealed class OperationWire
    {
        public decimal BalanceAfter { get; set; }
    }

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct,
        [CallerMemberName] string operation = "") where T : class
    {
        if (string.IsNullOrEmpty(options.ServerKey))
        {
            Fail(new GUMError(0, GUMErrorCodes.NotAuthenticated, "GUMServerOptions.ServerKey is not set"), operation);
            return null;
        }

        var response = await Http.Send<T>(method, path, body, headerName: GUMHttp.ServerKeyHeader,
            headerValue: options.ServerKey, ct: ct).ConfigureAwait(false);
        return Complete(response, operation);
    }

    private static string ResourcePath(Guid playerId, string code, string operation) =>
        $"api/server/players/{playerId}/resources/{GUMHttp.Segment(code)}/{operation}";
}
