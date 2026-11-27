namespace GUM.SDK.Internal;

// Форматы ответов сервера. Публичные модели SDK строятся из них и не повторяют протокол.

internal sealed class AuthWire
{
    public PlayerWire? Player { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public DateTimeOffset AccessTokenExpiresAt { get; set; }
}

internal sealed class PlayerWire
{
    public Guid Id { get; set; }
    public string? DisplayName { get; set; }
    public string? AvatarUrl { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public PlayerStatus Status { get; set; }

    public Player ToPlayer() => new()
    {
        Id = Id,
        Name = DisplayName ?? "",
        AvatarUrl = AvatarUrl,
        CreatedAt = CreatedAt,
        Status = Status
    };
}

internal sealed class RoomWire
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Guid OwnerId { get; set; }
    public int MaxPlayers { get; set; }
    public bool IsPrivate { get; set; }
    public RoomStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Type { get; set; }
    public bool IsMatchRoom { get; set; }
    public List<RoomPlayerWire> Players { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = new();
    /// <summary>Номер последнего события комнаты на момент снимка.</summary>
    public long Sequence { get; set; }
}

internal sealed class RoomPlayerWire
{
    public Guid PlayerId { get; set; }
    public string DisplayName { get; set; } = "";
    public string? AvatarUrl { get; set; }
    public DateTimeOffset JoinedAt { get; set; }
    public bool IsOwner { get; set; }
    public Dictionary<string, string> Properties { get; set; } = new();
}

internal sealed class PageWire<T>
{
    public List<T> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Total { get; set; }
}

internal sealed class BalanceWire
{
    public string Code { get; set; } = "";
    public decimal Amount { get; set; }
}

internal sealed class QueueWire
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

internal enum MatchmakingWireState
{
    Idle,
    Searching,
    Matched,
    Ready,
    Cancelled,
    Expired
}

internal sealed class MatchmakingStatusWire
{
    public bool HasActiveTicket { get; set; }
    public MatchmakingWireState State { get; set; }
    public TicketWire? Ticket { get; set; }
    public MatchWire? Match { get; set; }
}

internal sealed class TicketWire
{
    public Guid Id { get; set; }
    public string QueueName { get; set; } = "";
}

internal sealed class MatchWire
{
    public Guid Id { get; set; }
    public Guid? RoomId { get; set; }
    public List<MatchPlayerWire> Players { get; set; } = [];
}

internal sealed class MatchPlayerWire
{
    public Guid PlayerId { get; set; }
    public bool IsReady { get; set; }
}
