using System.Text.Json;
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
        ToAttachmentChanges(item.Attachments));

    public static AuthoritativeChange From(SyncConflictCurrentDto item) => new(
        item.Kind ?? string.Empty,
        item.Key ?? string.Empty,
        item.ServerRevision,
        item.Deleted,
        item.Payload,
        ToAttachmentChanges(item.Attachments),
        null,
        item.OriginOperationId);

    /// <summary>
    /// Snapshot/current-item attachments arrive in the server AttachmentRef shape
    /// (id, taskId, fileName, sizeBytes, sha256, addedAtUtc, serverRevision, deleted).
    /// The projection merge consumes AttachmentChange payloads, so materialize that
    /// payload here; otherwise attachment time, owner and revision are dropped.
    /// </summary>
    private static IReadOnlyList<AttachmentChangeDto>? ToAttachmentChanges(List<SnapshotAttachmentDto>? attachments)
    {
        if (attachments is null)
        {
            return null;
        }

        return attachments
            .Where(attachment => attachment.Id is not null && attachment.TaskId is not null)
            .Select(attachment => new AttachmentChangeDto
            {
                Id = attachment.Id,
                ServerRevision = attachment.ServerRevision,
                Deleted = attachment.Deleted,
                Payload = JsonSerializer.SerializeToElement(new
                {
                    id = attachment.Id,
                    taskId = attachment.TaskId,
                    fileName = attachment.FileName,
                    sizeBytes = attachment.SizeBytes,
                    sha256 = attachment.Sha256,
                    addedAtUtc = attachment.AddedAtUtc,
                }),
            })
            .ToList();
    }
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
