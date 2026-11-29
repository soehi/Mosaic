namespace Mosaic.Server.Attachments;

public sealed record AttachmentStaged(string StagingId, string Id, long SizeBytes, string Sha256);

/// <summary>
/// Byte-store protocol for sync-core. Revision conflicts are checked in CommitForSyncAsync;
/// unreferenced bytes never appear in an authoritative task/attachment aggregate.
/// </summary>
public interface IAttachmentStagingStore
{
    Task<AttachmentStaged> PrepareAsync(string userId, string id, string taskId, string fileName, long sizeBytes, string? sha256, Stream content, CancellationToken cancellationToken = default);
    /// <summary>Read-only lookup for a completed staging entry produced by an earlier upload.</summary>
    Task<AttachmentStaged?> FindStagedAsync(string userId, string id, string sha256, CancellationToken cancellationToken = default);
    /// <summary>Read-only lookup of a completed staging entry whose bytes match the committed attachment metadata.</summary>
    Task<(string StagingId, long CommittedRevision)?> FindCommittedAsync(string userId, string attachmentId, string sha256, long sizeBytes, CancellationToken cancellationToken = default);
    /// <summary>Transaction-bound variant: safe to call while the caller holds a write transaction (never opens its own session).</summary>
    Task<(string StagingId, long CommittedRevision)?> FindCommittedInTransactionAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string userId, string attachmentId, string sha256, long sizeBytes, CancellationToken cancellationToken = default);
    /// <summary>Authority-owned overload: resolves the attachment owner from committed metadata, not from wire input.</summary>
    Task<(string StagingId, long CommittedRevision)?> FindCommittedAsync(string attachmentId, string sha256, long sizeBytes, CancellationToken cancellationToken = default);
    Task<AttachmentItem> CommitAsync(string stagingId, CancellationToken cancellationToken = default);
    Task<AttachmentItem> CommitForSyncAsync(string stagingId, long expectedAttachmentRevision, long serverRevision, string taskId, CancellationToken cancellationToken = default);
    Task<AttachmentItem> CommitForSyncAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string stagingId, long expectedAttachmentRevision, long serverRevision, string taskId, CancellationToken cancellationToken = default);
    /// <summary>Publishes an already-uploaded attachment version inside the sync aggregate transaction without requiring stagingId in wire.</summary>
    Task<AttachmentItem> PublishForSyncAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string userId, string id, string expectedSha256, long expectedSizeBytes, string taskId, long expectedAttachmentRevision, long serverRevision, CancellationToken cancellationToken = default);
    Task<AttachmentStaged> VerifyAsync(string stagingId, CancellationToken cancellationToken = default);
    Task AbortAsync(string stagingId, CancellationToken cancellationToken = default);
    Task<int> CleanupAsync(CancellationToken cancellationToken = default);
}
