using System.Collections;
using System.Globalization;
using System.Text.Json;
using GUM.SDK.Internal;

namespace GUM.SDK;

/// <summary>
/// Свойства комнаты или игрока — состояние игры, которое хранит и проверяет GUM. Значения приходят строками
/// (как их хранит сервер), тип выбирает игра при чтении: <c>room.Me.Get&lt;int&gt;("money")</c>.
/// Отсутствующий ключ или значение другого формата — defaultValue. Объект неизменяемый: при каждом изменении
/// SDK заменяет его новым, поэтому его можно спокойно читать из UI в любой момент.
/// </summary>
public sealed class Properties : IReadOnlyDictionary<string, string>
{
    private readonly IReadOnlyDictionary<string, string> values;

    public static Properties Empty { get; } = new(new Dictionary<string, string>());

    internal Properties(IReadOnlyDictionary<string, string> values) => this.values = values;

    /// <summary>Значение как T: числа, bool, строки, Guid, даты, enum или JSON-объекты.</summary>
    public T Get<T>(string key, T defaultValue = default!) =>
        values.TryGetValue(key, out var value) && PropertyValue.TryParse<T>(value, out var result)
            ? result!
            : defaultValue;

    /// <summary>Применяет изменения сервера (null — ключ удалён) и возвращает новый объект.</summary>
    internal Properties With(IReadOnlyDictionary<string, string?> changes)
    {
        var copy = values.ToDictionary(p => p.Key, p => p.Value);
        foreach (var change in changes)
        {
            if (change.Value is null)
                copy.Remove(change.Key);
            else
                copy[change.Key] = change.Value;
        }

        return new Properties(copy);
    }

    public string this[string key] => values[key];
    public IEnumerable<string> Keys => values.Keys;
    public IEnumerable<string> Values => values.Values;
    public int Count => values.Count;
    public bool ContainsKey(string key) => values.ContainsKey(key);
    public bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() => string.Join(", ", values.Select(p => $"{p.Key}={p.Value}"));
}

/// <summary>Преобразование значений свойств в формат сервера и обратно (invariant culture, ISO 8601, JSON).</summary>
internal static class PropertyValue
{
    /// <summary>Значение в строку формата сервера; null — удалить свойство.</summary>
    public static string? Format(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        DateTimeOffset d => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        Enum e => e.ToString(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        JsonElement j => j.ValueKind == JsonValueKind.String ? j.GetString() : j.GetRawText(),
        _ => JsonSerializer.Serialize(value, GUMHttp.JsonOptions)
    };

    /// <summary>Число для «изменить на» (SendEvent/Add); null — значение не число.</summary>
    public static decimal? AsNumber(object? value) => value switch
    {
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        uint u => u,
        ulong u => u,
        decimal m => m,
        double d when !double.IsNaN(d) && !double.IsInfinity(d) => (decimal)d,
        float f when !float.IsNaN(f) && !float.IsInfinity(f) => (decimal)f,
        _ => null
    };

    public static bool TryParse<T>(string value, out T? result)
    {
        result = default;
        var parsed = Parse(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), value);
        if (parsed is null)
            return false;
        result = (T)parsed;
        return true;
    }

    private static object? Parse(Type type, string value)
    {
        var culture = CultureInfo.InvariantCulture;
        if (type == typeof(string))
            return value;
        if (type == typeof(int))
            return int.TryParse(value, NumberStyles.Integer, culture, out var i) ? i
                : decimal.TryParse(value, NumberStyles.Float, culture, out var di) && di >= int.MinValue && di <= int.MaxValue
                    ? (int)di : null;
        if (type == typeof(long))
            return long.TryParse(value, NumberStyles.Integer, culture, out var l) ? l
                : decimal.TryParse(value, NumberStyles.Float, culture, out var dl) && dl >= long.MinValue && dl <= long.MaxValue
                    ? (long)dl : null;
        if (type == typeof(double))
            return double.TryParse(value, NumberStyles.Float, culture, out var d) ? d : null;
        if (type == typeof(float))
            return float.TryParse(value, NumberStyles.Float, culture, out var f) ? f : null;
        if (type == typeof(decimal))
            return decimal.TryParse(value, NumberStyles.Float, culture, out var m) ? m : null;
        if (type == typeof(bool))
            return bool.TryParse(value, out var b) ? b : value == "1" ? true : value == "0" ? false : null;
        if (type == typeof(DateTimeOffset))
            return DateTimeOffset.TryParse(value, culture, DateTimeStyles.AssumeUniversal, out var dto) ? dto : null;
        if (type == typeof(DateTime))
            return DateTimeOffset.TryParse(value, culture, DateTimeStyles.AssumeUniversal, out var dt) ? dt.UtcDateTime : null;
        if (type == typeof(Guid))
            return Guid.TryParse(value, out var g) ? g : null;
        if (type.IsEnum)
            return Enum.IsDefined(type, value) ? Enum.Parse(type, value) : null;

        // Остальное (JsonElement, словари, свои классы) — JSON.
        try
        {
            return JsonSerializer.Deserialize(value, type, GUMHttp.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
