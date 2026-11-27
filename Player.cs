namespace GUM.SDK;

public enum PlayerStatus
{
    Guest,
    Registered,
    Blocked
}

/// <summary>Текущий игрок (<see cref="GUMClient.Player"/>).</summary>
public sealed class Player
{
    public Guid Id { get; set; }

    /// <summary>Имя, которое видят другие игроки.</summary>
    public string Name { get; set; } = "";

    public string? AvatarUrl { get; set; }
    public PlayerStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Гость: вход по устройству, без email. <see cref="GUMClient.Register"/> привяжет email.</summary>
    public bool IsGuest => Status == PlayerStatus.Guest;

    public override string ToString() => $"{Name} ({Id})";
}
