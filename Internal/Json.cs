using System.Text.Json;

namespace GUM.SDK.Internal;

internal static class Json
{
    /// <summary>Строковое поле JSON-объекта; нет поля или оно не строка — null.</summary>
    public static string? Str(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
            return null;
        return value.GetString();
    }

    public static long? Long(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
                                               && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : null;
}
