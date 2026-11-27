using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GUM.SDK.Internal;

/// <summary>Результат HTTP-вызова: либо значение, либо ошибка.</summary>
internal readonly struct GUMResponse<T>
{
    private GUMResponse(T? value, GUMError? error)
    {
        Value = value;
        Error = error;
    }

    public T? Value { get; }
    public GUMError? Error { get; }
    public bool Ok => Error is null;

    public static GUMResponse<T> Success(T? value) => new(value, null);
    public static GUMResponse<T> Failure(GUMError error) => new(default, error);
}

/// <summary>Маркер для запросов без тела ответа (204 No Content).</summary>
internal sealed class NoContent;

/// <summary>Транспорт: один HttpClient и один адрес (gateway), JSON, единый разбор ошибок.</summary>
internal sealed class GUMHttp : IDisposable
{
    public const string ProjectKeyHeader = "X-Gum-Project-Key";
    public const string ServerKeyHeader = "X-Gum-Server-Key";
    private const string CorrelationHeader = "X-Correlation-Id";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient http;
    private readonly Uri baseUri;

    public GUMHttp(string url, TimeSpan timeout, HttpMessageHandler? handler)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri))
            throw new ArgumentException($"Invalid GUM URL: '{url}'");
        baseUri = uri;
        http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = timeout;
    }

    /// <param name="headerName">Дополнительный заголовок: ключ проекта при входе или серверный ключ.</param>
    public async Task<GUMResponse<T>> Send<T>(HttpMethod method, string path, object? body = null,
        string? bearerToken = null, string? headerName = null, string? headerValue = null,
        CancellationToken ct = default)
    {
        // Относительный путь сохраняет префикс базового адреса (например, http://host/gum/).
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path.TrimStart('/')));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        if (bearerToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        if (headerName is not null && headerValue is not null)
            request.Headers.Add(headerName, headerValue);

        try
        {
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            var correlationId = response.Headers.TryGetValues(CorrelationHeader, out var values)
                ? values.FirstOrDefault()
                : null;
#if NETSTANDARD2_1
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#else
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
#endif

            if (!response.IsSuccessStatusCode)
                return GUMResponse<T>.Failure(ParseError((int)response.StatusCode, text, correlationId));

            if (typeof(T) == typeof(NoContent) || string.IsNullOrWhiteSpace(text))
                return GUMResponse<T>.Success(default);

            try
            {
                return GUMResponse<T>.Success(JsonSerializer.Deserialize<T>(text, JsonOptions));
            }
            catch (JsonException e)
            {
                return GUMResponse<T>.Failure(new GUMError((int)response.StatusCode, GUMErrorCodes.InvalidResponse,
                    $"Cannot parse server response: {e.Message}", correlationId));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return GUMResponse<T>.Failure(new GUMError(0, GUMErrorCodes.Timeout,
                $"GUM did not respond in {http.Timeout.TotalSeconds:0} s"));
        }
        catch (HttpRequestException e)
        {
            return GUMResponse<T>.Failure(new GUMError(0, GUMErrorCodes.NetworkError,
                $"GUM is unreachable: {e.Message}"));
        }
    }

    public async Task<bool> IsReachable(GUMService service, CancellationToken ct)
    {
        try
        {
            using var response = await http
                .GetAsync(new Uri(baseUri, "health/" + service.ToString().ToLowerInvariant()),
                    HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static GUMError ParseError(int status, string text, string? correlationId)
    {
        try
        {
            var body = JsonSerializer.Deserialize<ErrorBody>(text, JsonOptions);
            if (!string.IsNullOrEmpty(body?.Error))
                return new GUMError(status, body.Error, body.Message ?? body.Error, correlationId);
        }
        catch (JsonException)
        {
            // Тело не в формате {"error","message"} — например, ответ прокси.
        }

        var code = status switch
        {
            401 => GUMErrorCodes.Unauthorized,
            404 => GUMErrorCodes.NotFound,
            429 => GUMErrorCodes.RateLimited,
            >= 500 => GUMErrorCodes.InternalError,
            _ => $"http_{status}"
        };
        return new GUMError(status, code, $"HTTP {status}", correlationId);
    }

    /// <summary>Собирает query string, пропуская null-значения.</summary>
    public static string Query(string path, params (string Name, object? Value)[] parameters)
    {
        var builder = new StringBuilder(path);
        var separator = '?';
        foreach (var (name, value) in parameters)
        {
            if (value is null)
                continue;
            var text = value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : value.ToString();
            builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(text ?? ""));
            separator = '&';
        }

        return builder.ToString();
    }

    public static string Segment(string value) => Uri.EscapeDataString(value);

    public void Dispose() => http.Dispose();

    private sealed class ErrorBody
    {
        public string? Error { get; set; }
        public string? Message { get; set; }
    }
}
