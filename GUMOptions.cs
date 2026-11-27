namespace GUM.SDK;

/// <summary>Сервисы платформы GUM (для проверки доступности).</summary>
public enum GUMService
{
    Auth,
    Rooms,
    Matchmaking,
    Resources
}

/// <summary>Настройки подключения игры к GUM. Обязательны только <see cref="Url"/> и <see cref="ProjectKey"/>.</summary>
public sealed class GUMOptions
{
    /// <summary>Адрес gateway платформы (docker compose — http://localhost:3000).</summary>
    public string Url { get; set; } = "http://localhost:3000";

    /// <summary>Клиентский ключ проекта (gum_..., выпускается в панели GUM). Обязателен для входа.</summary>
    public string? ProjectKey { get; set; }

    /// <summary>
    /// Запоминать игрока между запусками: deviceId гостя и Refresh Token хранятся в файле, и
    /// <see cref="GUMClient.Login(CancellationToken)"/> входит без повторной регистрации. По умолчанию true.
    /// </summary>
    public bool SaveSession { get; set; } = true;

    /// <summary>
    /// Файл сессии. По умолчанию — LocalApplicationData/GUM/session-….json (свой для адреса и ключа проекта).
    /// В Unity можно указать Path.Combine(Application.persistentDataPath, "gum-session.json").
    /// </summary>
    public string? SessionFile { get; set; }

    /// <summary>
    /// Имя профиля: отдельный файл сессии, то есть отдельный игрок на этом устройстве
    /// (например, чтобы запустить два окна игры на одном компьютере).
    /// </summary>
    public string? Profile { get; set; }

    /// <summary>
    /// Где вызывать события SDK (изменения комнат, LoggedOut, Error). По умолчанию — SynchronizationContext
    /// потока, создавшего <see cref="GUMClient"/>: в Unity это главный поток. null — в фоновом потоке SDK.
    /// </summary>
    public SynchronizationContext? CallbackContext { get; set; } = SynchronizationContext.Current;

    /// <summary>Таймаут одного запроса.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Куда писать сообщения об ошибках. null — не логировать. В Unity: <c>UnityEngine.Debug.LogWarning</c>.</summary>
    public Action<string>? Logger { get; set; } = message => Console.Error.WriteLine(message);

    /// <summary>Свой HTTP handler (прокси, тесты). SDK его не освобождает.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    /// <summary>За сколько до истечения Access Token SDK обновляет его заранее.</summary>
    internal TimeSpan RefreshBeforeExpiry { get; set; } = TimeSpan.FromSeconds(30);
}
