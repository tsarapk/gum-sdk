using GUM.SDK.Internal;

namespace GUM.SDK;

/// <summary>
/// Общая часть клиентов: методы SDK не бросают исключений из-за ответов сервера,
/// а возвращают null / false и сохраняют причину в <see cref="LastError"/>.
/// Исключение — отмена через CancellationToken (OperationCanceledException).
/// </summary>
public abstract class GUMClientBase : IDisposable
{
    private readonly Action<string>? logger;
    private GUMError? lastError;

    private protected GUMClientBase(GUMHttp http, Action<string>? logger)
    {
        Http = http;
        this.logger = logger;
    }

    private protected GUMHttp Http { get; }

    /// <summary>Ошибка последнего неудачного вызова; сбрасывается при успешном вызове.</summary>
    public GUMError? LastError => Volatile.Read(ref lastError);

    /// <summary>
    /// Вызывается при каждой ошибке — удобно для журнала ошибок или общего уведомления в UI.
    /// </summary>
    public event Action<GUMError>? Error;

    /// <summary>Превращает ответ в значение для пользователя и обновляет LastError.</summary>
    private protected T? Complete<T>(GUMResponse<T> response, string operation) where T : class
    {
        if (response.Ok)
        {
            ClearError();
            return response.Value;
        }

        Fail(response.Error!, operation);
        return null;
    }

    private protected bool Complete(GUMResponse<NoContent> response, string operation)
    {
        if (response.Ok)
        {
            ClearError();
            return true;
        }

        Fail(response.Error!, operation);
        return false;
    }

    private protected void ClearError() => Volatile.Write(ref lastError, null);

    private protected void Fail(GUMError error, string operation)
    {
        Volatile.Write(ref lastError, error);
        logger?.Invoke($"[GUM] {operation} failed: {error}");
        RaiseError(error);
    }

    /// <summary>Вызывает событие Error (GUMClient — в потоке событий игры).</summary>
    private protected virtual void RaiseError(GUMError error) => Error?.Invoke(error);

    public virtual void Dispose()
    {
        Http.Dispose();
        GC.SuppressFinalize(this);
    }
}
