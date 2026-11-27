using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GUM.SDK.Internal;

/// <summary>
/// Данные «устройства» между запусками игры: deviceId гостевого входа и Refresh Token последней сессии.
/// Файл JSON в <see cref="GUMOptions.SessionFile"/> (по умолчанию — LocalApplicationData/GUM). Ошибки
/// чтения/записи не ломают игру: без файла вход просто начнётся заново.
/// </summary>
internal sealed class SessionStore
{
    private readonly object sync = new();
    private readonly string? path;
    private readonly Action<string>? logger;
    private Data data = new();

    public SessionStore(GUMOptions options)
    {
        logger = options.Logger;
        if (!options.SaveSession)
        {
            data.DeviceId = Guid.NewGuid().ToString();
            return;
        }

        path = options.SessionFile ?? DefaultPath(options);
        Load();
    }

    public string DeviceId
    {
        get
        {
            lock (sync)
                return data.DeviceId;
        }
    }

    public string? RefreshToken
    {
        get
        {
            lock (sync)
                return data.RefreshToken;
        }
    }

    public void SetRefreshToken(string? refreshToken)
    {
        lock (sync)
        {
            if (data.RefreshToken == refreshToken)
                return;
            data.RefreshToken = refreshToken;
            Save();
        }
    }

    /// <summary>Файл зависит от адреса, ключа проекта и профиля: у каждой игры и профиля — свой игрок.</summary>
    private static string DefaultPath(GUMOptions options)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes($"{options.Url}|{options.ProjectKey}"));
        var name = BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(options.Profile))
            name += "-" + string.Concat(options.Profile!.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(folder))
            folder = AppContext.BaseDirectory;
        return Path.Combine(folder, "GUM", $"session-{name}.json");
    }

    private void Load()
    {
        try
        {
            if (path is not null && File.Exists(path))
                data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new Data();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger?.Invoke($"[GUM] Cannot read session file {path}: {e.Message}");
            data = new Data();
        }

        if (!Guid.TryParse(data.DeviceId, out _))
        {
            data.DeviceId = Guid.NewGuid().ToString();
            Save();
        }
    }

    private void Save()
    {
        if (path is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(data));
            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger?.Invoke($"[GUM] Cannot write session file {path}: {e.Message}");
        }
    }

    private sealed class Data
    {
        public string DeviceId { get; set; } = "";
        public string? RefreshToken { get; set; }
    }
}
