namespace Mosaic.Mobile.Core.Projection;

/// <summary>Snapshot provenance and the last contiguously applied v2 cursor.</summary>
public sealed record ProjectionBaseline(
    string SnapshotId,
    long ServerRevision,
    DateTimeOffset SnapshotCreatedAt,
    string? Cursor,
    DateTimeOffset RestoredAtUtc,
    string? Epoch = null);

public sealed record ProjectionCounts(int Visible, int Open, int Archived);

public enum ProjectionOpenStatus
{
    Opened = 0,
    OwnerMismatch,
    SchemaMismatch,
    Corrupt,
    Busy,
    Io,
    CommitFailed,
}

public sealed record ProjectionOpenResult(ProjectionOpenStatus Status, TaskProjection? Projection, string? Detail)
{
    public bool IsOpened => Status == ProjectionOpenStatus.Opened && Projection is not null;
    public static ProjectionOpenResult Opened(TaskProjection projection) => new(ProjectionOpenStatus.Opened, projection, null);
    public static ProjectionOpenResult Failed(ProjectionOpenStatus status, string detail) => new(status, null, detail);
}

public sealed record AttachmentMetadata(
    string Id,
    string TaskId,
    string FileName,
    long SizeBytes,
    string Sha256,
    string AddedAtUtc,
    long ServerRevision);

public sealed record ProjectionDisplay(
    IReadOnlyList<SyncedTask> Tasks,
    ProjectionCounts Counts,
    long RenderVersion,
    string OwnerKey,
    string? Epoch,
    string? Cursor,
    DateTimeOffset? LastSuccessfulSyncAtUtc,
    string? BlockedError);

public sealed record CommandQueueView(
    string ItemKey,
    long IntentGeneration,
    string IntentKind,
    string IntentJson,
    string? OperationId,
    string? RequestJson,
    string? RequestSha256,
    long BaseServerRevision,
    long ClientRevision,
    string State,
    int AttemptCount,
    DateTimeOffset? NextAttemptAtUtc,
    string? LastErrorCode,
    string? BaseProofJson,
    string? NextIntentJson,
    string? NextBaseProofJson,
    long? NextBaseServerRevision,
    long? NextClientRevision);

public sealed record SyncConflictRecord(
    string ConflictId,
    string ItemKey,
    long BaseServerRevision,
    string? AuthoritativeJson,
    string LocalIntentJson,
    string Reason,
    string Status,
    string? OperationId,
    DateTimeOffset CreatedAtUtc);

public sealed class ProjectionStorageException(string code, Exception inner) : InvalidOperationException(code, inner)
{
    public string Code { get; } = code;
}
