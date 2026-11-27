using System.Text.Json;
using GUM.SDK.Internal;

namespace GUM.SDK;

public enum RoomStatus
{
    Open,
    Full,
    Closed
}

/// <summary>Комната в списке (<see cref="GUMClient.GetRooms"/>): чтобы войти, вызовите <see cref="GUMClient.JoinRoom(Guid, string?, CancellationToken)"/>.</summary>
public sealed class RoomInfo
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Тип комнаты — код шаблона из панели; null — комната без шаблона.</summary>
    public string? Type { get; set; }
    public Guid OwnerId { get; set; }
    public int MaxPlayers { get; set; }
    public int CurrentPlayers { get; set; }
    public bool IsPrivate { get; set; }
    public RoomStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Комната группы подбора: в неё входят только участники группы.</summary>
    public bool IsMatchRoom { get; set; }

    public bool CanJoin => Status == RoomStatus.Open && CurrentPlayers < MaxPlayers && !IsMatchRoom;
}

/// <summary>Тип комнаты — шаблон из панели (<see cref="GUMClient.GetRoomTypes"/>).</summary>
public sealed class RoomType
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int MaxPlayers { get; set; }
    /// <summary>Manual — комнаты из списка; Queue — только подбор игроков (<see cref="GUMClient.FindMatch"/>).</summary>
    public string MatchmakingMode { get; set; } = "";
    public bool IsMatchmaking => MatchmakingMode == "Queue";
    /// <summary>Правила свойств — справочно (проверяет их сервер).</summary>
    public IReadOnlyList<PropertyRule> Properties { get; set; } = [];
}

/// <summary>Правило свойства из шаблона комнаты (справочно: проверяет его GUM).</summary>
public sealed class PropertyRule
{
    public string Key { get; set; } = "";
    /// <summary>Room или Player.</summary>
    public string Scope { get; set; } = "";
    /// <summary>String, Integer, Float, Boolean, DateTime или Json.</summary>
    public string Type { get; set; } = "";
    public string? DefaultValue { get; set; }
    public string? Description { get; set; }
    /// <summary>Кто меняет: Owner, Self или Anyone.</summary>
    public string Writer { get; set; } = "";
    public bool Mutable { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public decimal? MinChange { get; set; }
    public decimal? MaxChange { get; set; }
    /// <summary>Код ресурса, баланс которого показывает свойство игрока.</summary>
    public string? Resource { get; set; }
    public decimal? MaxGain { get; set; }
}

/// <summary>Сообщение игрока в комнате (<see cref="Room.MessageReceived"/>).</summary>
public sealed class RoomMessage
{
    public string Type { get; set; } = "";
    /// <summary>Отправитель — определяет сервер, подделать его нельзя. null — игрок уже вышел.</summary>
    public RoomPlayer? Sender { get; set; }
    public Guid SenderId { get; set; }
    public JsonElement Data { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Данные как T; default — если данных нет или они другого формата.</summary>
    public T? DataAs<T>()
    {
        if (Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return default;
        try
        {
            return Data.Deserialize<T>(GUMHttp.JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}

/// <summary>Стадия подбора игроков (<see cref="GUMClient.FindMatch"/>).</summary>
public enum MatchState
{
    /// <summary>В очереди, ищем соперников.</summary>
    Searching,
    /// <summary>Группа найдена, ждём подтверждения остальных.</summary>
    Found,
    /// <summary>Все готовы, сервер создаёт комнату.</summary>
    Starting
}

/// <summary>Состояние соединения с GUM для событий в реальном времени.</summary>
public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    /// <summary>Связь потеряна; SDK переподключится и догонит пропущенное сам.</summary>
    Reconnecting
}

/// <summary>Ресурс игры (gold, gems, xp …).</summary>
public sealed class ResourceInfo
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}

public enum TransactionType
{
    Credit,
    Debit
}

/// <summary>Запись истории операций ресурса.</summary>
public sealed class ResourceTransaction
{
    public Guid Id { get; set; }
    public TransactionType Type { get; set; }
    /// <summary>Всегда положительное; направление — <see cref="Type"/>.</summary>
    public decimal Amount { get; set; }
    public decimal BalanceAfter { get; set; }
    public string? Reason { get; set; }
    public string? ReferenceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
