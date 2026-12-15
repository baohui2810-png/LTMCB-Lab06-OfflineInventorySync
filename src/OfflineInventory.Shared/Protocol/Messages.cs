using System.Text.Json;
using System.Text.Json.Serialization;
using OfflineInventory.Shared.Models;

namespace OfflineInventory.Shared.Protocol;

public enum MessageType
{
    Hello = 1,
    HelloAck = 2,
    FullSnapshot = 3,
    SyncPull = 4,
    SyncEvents = 5,
    SubmitOp = 6,
    OpAck = 7,
    OpConflict = 8,
    ResolveConflict = 9,
    ResolveConflictAck = 10,
    BroadcastEvent = 11,
    Ping = 12,
    Pong = 13,
    Error = 14
}

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static PacketEnvelope Create<T>(MessageType type, T payload, string? correlationId = null)
    {
        return new PacketEnvelope
        {
            Type = type,
            CorrelationId = correlationId ?? Guid.NewGuid().ToString("N"),
            PayloadJson = JsonSerializer.Serialize(payload, Options)
        };
    }

    public static T DeserializePayload<T>(PacketEnvelope envelope)
    {
        return JsonSerializer.Deserialize<T>(envelope.PayloadJson, Options)
            ?? throw new InvalidDataException($"Cannot deserialize payload for message type {envelope.Type}.");
    }
}

public sealed class PacketEnvelope
{
    public MessageType Type { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = "{}";
}

public sealed class HelloPayload
{
    public string BranchId { get; set; } = string.Empty;
    public long LastServerSeq { get; set; }
    public bool HasLocalSnapshot { get; set; }
}

public sealed class HelloAckPayload
{
    public string BranchId { get; set; } = string.Empty;
    public long CurrentServerSeq { get; set; }
    public bool FullSnapshotRequired { get; set; }
    public string ServerTimeUtc { get; set; } = string.Empty;
}

public sealed class FullSnapshotPayload
{
    public long SnapshotSeq { get; set; }
    public List<Product> Products { get; set; } = new();
    public List<StockTransaction> Transactions { get; set; } = new();
    public List<ConflictRecord> Conflicts { get; set; } = new();
}

public sealed class SyncPullPayload
{
    public long SinceServerSeq { get; set; }
}

public sealed class SyncEventItem
{
    public long ServerSeq { get; set; }
    public string OpId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public Product? ProductSnapshot { get; set; }
    public StockTransaction? Transaction { get; set; }
    public ConflictRecord? Conflict { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class SyncEventsPayload
{
    public long LatestServerSeq { get; set; }
    public List<SyncEventItem> Events { get; set; } = new();
}

public sealed class SubmitOpPayload
{
    public string OpId { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string OpType { get; set; } = string.Empty;
    public int QuantityDelta { get; set; }
    public string NewName { get; set; } = string.Empty;
    public string OldName { get; set; } = string.Empty;
    public long BaseNameVersion { get; set; }
    public string Note { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class OpAckPayload
{
    public string OpId { get; set; } = string.Empty;
    public bool Accepted { get; set; }
    public bool Duplicate { get; set; }
    public long ServerSeq { get; set; }
    public string Message { get; set; } = string.Empty;
    public Product? ProductSnapshot { get; set; }
    public StockTransaction? Transaction { get; set; }
}

public sealed class OpConflictPayload
{
    public string OpId { get; set; } = string.Empty;
    public ConflictRecord Conflict { get; set; } = new();
    public Product? CurrentProduct { get; set; }
}

public sealed class ResolveConflictPayload
{
    public string ConflictId { get; set; } = string.Empty;
    public string OpId { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public string Resolution { get; set; } = string.Empty;
    public string ChosenName { get; set; } = string.Empty;
    public long ExpectedServerVersion { get; set; }
}

public sealed class ResolveConflictAckPayload
{
    public string ConflictId { get; set; } = string.Empty;
    public string OpId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public bool VersionChangedAgain { get; set; }
    public long ServerSeq { get; set; }
    public string Message { get; set; } = string.Empty;
    public Product? ProductSnapshot { get; set; }
    public ConflictRecord? UpdatedConflict { get; set; }
}

public sealed class BroadcastEventPayload
{
    public SyncEventItem Event { get; set; } = new();
}

public sealed class PingPayload
{
    public long TimestampMs { get; set; }
}

public sealed class PongPayload
{
    public long TimestampMs { get; set; }
    public long CurrentServerSeq { get; set; }
}

public sealed class ErrorPayload
{
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}
