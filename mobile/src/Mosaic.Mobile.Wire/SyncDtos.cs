using System.Text.Json;

namespace Mosaic.Mobile.Wire;

/// <summary>Frozen syncProtocol=2 aggregate command.</summary>
public sealed record ChangePushRequestDto
{
    public int Protocol { get; init; } = 2;
    public string DeviceId { get; init; } = string.Empty;
    public string Kind { get; init; } = SyncKinds.Task;
    public string Key { get; init; } = string.Empty;
    public JsonElement? Payload { get; init; }
    public bool Deleted { get; init; }
    public long BaseServerRevision { get; init; }
    public JsonElement? BaseProof { get; init; }
    public long ClientRevision { get; init; }
    public string ClientOperationId { get; init; } = string.Empty;
    public string IdempotencyKey { get; init; } = string.Empty;
    public List<AttachmentChangeDto> Attachments { get; init; } = [];
}

public sealed record SyncChangeDto
{
    public string? Cursor { get; init; }
    public long ServerRevision { get; init; }
    public string? Kind { get; init; }
    public string? Key { get; init; }
    public bool Deleted { get; init; }
    public JsonElement? Payload { get; init; }
    public string? DeviceId { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? OriginOperationId { get; init; }
}

public sealed record ChangePushResponseDto
{
    public int Protocol { get; init; }
    public string? Outcome { get; init; }
    public SyncChangeDto? Change { get; init; }
    public List<SyncChangeDto>? Changes { get; init; }
    public CommandReceiptDto? Receipt { get; init; }
    public bool Replayed { get; init; }
    public string? Epoch { get; init; }
    public string? Cursor { get; init; }
    public string? AckCursor { get; init; }
}

public sealed record CommandReceiptDto
{
    public string? OperationId { get; init; }
    public string? RequestSha256 { get; init; }
    public string? Outcome { get; init; }
    public long ServerRevision { get; init; }
    public string? Cursor { get; init; }
    public string? AckCursor { get; init; }
    public SyncChangeDto? Change { get; init; }
    public List<SyncChangeDto>? Changes { get; init; }
    public string? ReceiptStatus { get; init; }
    public bool RequiresSnapshot { get; init; }
}

public sealed record SyncChangePageDto
{
    public int Protocol { get; init; }
    public string? Epoch { get; init; }
    public string? Floor { get; init; }
    public List<SyncChangeDto>? Changes { get; init; }
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
}

public sealed record SyncCapabilitiesDto
{
    public int Protocol { get; init; }
    public int MinClientProtocol { get; init; }
    public string? Epoch { get; init; }
    public string? MigrationState { get; init; }
    public List<string>? Features { get; init; }
    public bool LegacyWritesAccepted { get; init; }
    public string? ServerVersion { get; init; }
}

public sealed record CommandLookupDto
{
    public bool Found { get; init; }
    public CommandReceiptDto? Receipt { get; init; }
    public string? Epoch { get; init; }
    public ChangePushResponseDto? Response { get; init; }
}

public sealed record ItemLookupDto
{
    public SyncConflictCurrentDto? Item { get; init; }
    public string? Epoch { get; init; }
}

public sealed record SyncConflictDetailsDto
{
    public string? OperationId { get; init; }
    public string? RequestSha256 { get; init; }
    public long BaseServerRevision { get; init; }
    public SyncConflictCurrentDto? Current { get; init; }
}

public sealed record SyncConflictCurrentDto
{
    public string? Kind { get; init; }
    public string? Key { get; init; }
    public long ServerRevision { get; init; }
    public bool Deleted { get; init; }
    public JsonElement? Payload { get; init; }
    public List<SnapshotAttachmentDto>? Attachments { get; init; }
    public string? OriginOperationId { get; init; }
}

public sealed record SnapshotItemDto
{
    public string? Kind { get; init; }
    public string? Key { get; init; }
    public long ServerRevision { get; init; }
    public long Revision { get; init; }
    public bool Deleted { get; init; }
    public JsonElement? Payload { get; init; }
    public List<SnapshotAttachmentDto>? Attachments { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? TaskVersion { get; init; }
}

/// <summary>
/// Snapshot attachment exactly as the server's <c>AttachmentRef</c> serializes it
/// (V2SnapshotService.cs). Keep every property so the client-side snapshot digest
/// reproduces the server's canonical hash input byte for byte.
/// </summary>
public sealed record SnapshotAttachmentDto
{
    public string? Id { get; init; }
    public string? TaskId { get; init; }
    public string? FileName { get; init; }
    public long SizeBytes { get; init; }
    public string? Sha256 { get; init; }
    public string? AddedAtUtc { get; init; }
    public long ServerRevision { get; init; }
    public bool Deleted { get; init; }
}

public sealed record SnapshotV2Dto
{
    public int Protocol { get; init; }
    public string? Format { get; init; }
    public string? SnapshotId { get; init; }
    public long Sequence { get; init; }
    public string? Epoch { get; init; }
    public string? Floor { get; init; }
    public string? Cursor { get; init; }
    public string? StartCursor { get; init; }
    public bool SelfContained { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? ContentSha256 { get; init; }
    public List<SnapshotItemDto>? Items { get; init; }
    public int PendingConflictCount { get; init; }
}

public sealed record AttachmentChangeDto
{
    public string? Id { get; init; }
    public long BaseServerRevision { get; init; }
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ServerRevision { get; init; }
    public bool Deleted { get; init; }
    public JsonElement? Payload { get; init; }
}

public static class SyncKinds
{
    public const string Task = "task";
    public const string Setting = "setting";
    public const string Attachment = "attachment";
}
