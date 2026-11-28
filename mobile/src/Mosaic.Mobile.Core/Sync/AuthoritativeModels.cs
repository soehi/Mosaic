using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Sync;

public sealed record AuthoritativeChange(
    string Kind,
    string Key,
    long ServerRevision,
    bool Deleted,
    System.Text.Json.JsonElement? Payload,
    IReadOnlyList<AttachmentChangeDto>? Attachments = null,
    string? Cursor = null,
    string? OriginOperationId = null)
{
    public static AuthoritativeChange From(SyncChangeDto change) => new(
        change.Kind ?? string.Empty,
        change.Key ?? string.Empty,
        change.ServerRevision,
        change.Deleted,
        change.Payload,
        null,
        change.Cursor,
        change.OriginOperationId);

    public static AuthoritativeChange From(SnapshotItemDto item) => new(
        item.Kind ?? string.Empty,
        item.Key ?? string.Empty,
        item.ServerRevision,
        item.Deleted,
        item.Payload,
        item.Attachments);

    public static AuthoritativeChange From(SyncConflictCurrentDto item) => new(
        item.Kind ?? string.Empty,
        item.Key ?? string.Empty,
        item.ServerRevision,
        item.Deleted,
        item.Payload,
        item.Attachments,
        null,
        item.OriginOperationId);
}

public sealed record CommandMaterialization(
    string OperationId,
    ChangePushRequestDto Request,
    string RequestJson,
    string RequestSha256);

public enum CommandDispatchStage
{
    NotSent,
    Sent,
}

public enum SyncActionOutcome
{
    Completed,
    Queued,
    Unknown,
    Conflict,
    Rejected,
    SessionExpired,
    CapabilityUnsupported,
    NeedsSnapshot,
    Offline,
    RateLimited,
    StorageError,
    Cancelled,
}
