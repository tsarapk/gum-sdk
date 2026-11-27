namespace GUM.SDK;

/// <summary>
/// Ошибка последнего вызова SDK. Code совпадает с полем "error" в ответе сервиса
/// (см. <see cref="GUMErrorCodes"/>), для сетевых ошибок StatusCode = 0.
/// </summary>
public sealed class GUMError
{
    public GUMError(int statusCode, string code, string message, string? correlationId = null)
    {
        StatusCode = statusCode;
        Code = code;
        Message = message;
        CorrelationId = correlationId;
    }

    /// <summary>HTTP status code; 0 — запрос не дошёл до сервера.</summary>
    public int StatusCode { get; }

    /// <summary>Машиночитаемый код ошибки, например "room_full".</summary>
    public string Code { get; }

    public string Message { get; }

    /// <summary>X-Correlation-Id запроса — по нему ошибку можно найти в логах сервисов.</summary>
    public string? CorrelationId { get; }

    public bool IsNetworkError => StatusCode == 0;

    public bool Is(string code) => string.Equals(Code, code, StringComparison.Ordinal);

    public override string ToString() =>
        StatusCode == 0 ? $"{Code}: {Message}" : $"{StatusCode} {Code}: {Message}";
}

/// <summary>Коды ошибок платформы.</summary>
public static class GUMErrorCodes
{
    // SDK
    public const string NetworkError = "network_error";
    public const string Timeout = "timeout";
    public const string InvalidResponse = "invalid_response";
    public const string NotAuthenticated = "not_authenticated";
    public const string NotFound = "not_found";
    /// <summary>Игрок уже не в этой комнате (вышел, исключён, комната удалена).</summary>
    public const string NotInRoom = "not_in_room";
    /// <summary>FindMatch: за время ожидания очереди соперники не нашлись.</summary>
    public const string MatchmakingTimeout = "matchmaking_timeout";

    // Общие
    public const string InvalidRequest = "invalid_request";
    public const string Unauthorized = "unauthorized";
    public const string RateLimited = "rate_limited";
    public const string InternalError = "internal_error";

    // Auth
    public const string InvalidCredentials = "invalid_credentials";
    public const string InvalidRefreshToken = "invalid_refresh_token";
    public const string PlayerBlocked = "player_blocked";
    public const string ProjectKeyRequired = "project_key_required";
    public const string InvalidProjectKey = "invalid_project_key";
    public const string ProjectsUnavailable = "projects_unavailable";
    public const string EmailTaken = "email_taken";
    public const string AlreadyRegistered = "already_registered";
    public const string ConcurrentUpdate = "concurrent_update";

    // Rooms
    public const string RoomNotFound = "room_not_found";
    public const string RoomFull = "room_full";
    public const string RoomClosed = "room_closed";
    public const string NotRoomOwner = "not_room_owner";
    public const string InvalidRoomPassword = "invalid_room_password";
    public const string PlayerNotFound = "player_not_found";
    public const string CannotKickSelf = "cannot_kick_self";
    public const string TemplateNotFound = "template_not_found";
    public const string TemplateIsForMatchmaking = "template_is_for_matchmaking";

    // Правила свойств (шаблон комнаты) — почему GUM отклонил SendEvent / Set / Add
    public const string UnknownProperty = "unknown_property";
    public const string InvalidPropertyType = "invalid_property_type";
    public const string PropertyRequired = "property_required";
    public const string PropertyNotMutable = "property_not_mutable";
    public const string RoomPropertiesDisabled = "room_properties_disabled";
    /// <summary>Это свойство меняет не текущий игрок (только владелец / только сам игрок).</summary>
    public const string PropertyForbidden = "property_forbidden";
    /// <summary>Свойство можно только изменить на число (шаг), а не задать.</summary>
    public const string PropertyChangeOnly = "property_change_only";
    /// <summary>Значение вне min/max или шаг вне допустимого.</summary>
    public const string PropertyOutOfRange = "property_out_of_range";
    /// <summary>Лимит получения ресурса в одной комнате (MaxGain) исчерпан.</summary>
    public const string GainLimitExceeded = "gain_limit_exceeded";
    public const string ResourcesUnavailable = "resources_unavailable";

    // Realtime (сообщения WebSocket; status — как у HTTP)
    public const string RealtimeNotConnected = "realtime_not_connected";
    public const string InvalidTicket = "invalid_ticket";
    public const string TooManyConnections = "too_many_connections";
    public const string NotRoomMember = "not_room_member";
    public const string NotSubscribed = "not_subscribed";
    public const string TooManySubscriptions = "too_many_subscriptions";
    public const string EventIdConflict = "event_id_conflict";
    public const string SessionMismatch = "session_mismatch";

    // Matchmaking
    public const string QueueNotFound = "queue_not_found";
    public const string QueueInactive = "queue_inactive";
    public const string AlreadyInMatchmaking = "already_in_matchmaking";
    public const string AlreadyMatched = "already_matched";
    public const string MatchNotFound = "match_not_found";
    public const string NotMatchParticipant = "not_match_participant";
    public const string MatchNotForming = "match_not_forming";

    // Resources
    public const string ResourceNotFound = "resource_not_found";
    public const string InsufficientFunds = "insufficient_funds";
    public const string BalanceLimitExceeded = "balance_limit_exceeded";
    public const string ReferenceIdConflict = "reference_id_conflict";
    public const string PublicCreditDisabled = "public_credit_disabled";
    public const string CreditDisabled = "credit_disabled";
    public const string DebitDisabled = "debit_disabled";
    public const string ClientDebitDisabled = "client_debit_disabled";
    public const string AmountLimitExceeded = "amount_limit_exceeded";
}
