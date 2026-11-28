using System.Text.Json;
using Mosaic.Contracts;

namespace Mosaic.Sync.Contracts;

public static class SyncItemKinds { public const string Task = "task"; public const string Setting = "setting"; }
public static class SyncErrorCodes
{
    public const string NotSignedIn = "SYNC_NOT_SIGNED_IN";
    public const string Disabled = "SYNC_DISABLED";
    public const string Conflict = "SYNC_CONFLICT";
    public const string NetworkUnavailable = "SYNC_NETWORK";
    public const string ServerUntrusted = "SYNC_SERVER_UNTRUSTED";
    public const string SnapshotInvalid = "SYNC_SNAPSHOT_INVALID";
    public const string CursorReset = "SYNC_CURSOR_RESET";
}
public sealed record SyncAttachmentRef(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, string AddedAtUtc, bool Deleted);
public sealed record SyncAttachmentChange(string Operation, string Id, string Sha256, long SizeBytes, string? FileName, DateTimeOffset? AddedAtUtc);
public sealed record SyncCommand(string OperationId, string? SourceOperation, string Kind, string Key, JsonElement? Payload, bool Deleted,
    long BaseServerRevision, long ClientRevision, string SchemaVersion, JsonElement? BaseProof, IReadOnlyList<SyncAttachmentChange> Attachments);
public sealed record SyncAuthoritative(string Kind, string Key, long ServerRevision, bool Deleted, JsonElement? Payload, IReadOnlyList<SyncAttachmentRef> Attachments);
public sealed record SyncConflict(string Kind, string Key, long BaseServerRevision, SyncAuthoritative Authoritative, JsonElement? LocalPayload, long LocalClientRevision);
public sealed record SyncReceipt(string Outcome, long? ServerRevision, SyncAuthoritative? Authoritative, IReadOnlyList<SyncConflict> Conflicts, long? Cursor, string? MigrationState);
public sealed record SyncCommandResult(string OperationId, string Outcome, SyncReceipt Receipt);
public sealed record SyncCapabilities(int SyncProtocol, string Canonicalization, IReadOnlyList<string> Features, int MinSupportedProtocol);
public sealed record SyncSnapshot(string SnapshotId, long Sequence, string Epoch, long Cursor, long Floor, IReadOnlyList<SyncAuthoritative> Items, IReadOnlyList<SyncAttachmentRef> Attachments);
public sealed record SyncPage(IReadOnlyList<SyncAuthoritative> Items, long NextCursor, bool HasMore, long Floor, string Epoch);
public sealed record SyncStatus(bool IsRunning, int PendingOperations, int ConflictCount, long Cursor, string? Epoch, DateTimeOffset? LastAttemptAtUtc, DateTimeOffset? LastSuccessAtUtc, string? LastError);
public sealed record SyncRunSummary(int Pushed, int Pulled, int Conflicts, bool ResetRequired, string? Detail = null);
public interface ISyncTransport
{
    Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint endpoint, string accessToken, string deviceId, SyncCommand command, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint endpoint, string accessToken, string deviceId, long cursor, string epoch, int limit, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint endpoint, string accessToken, string snapshotId, CancellationToken cancellationToken = default);
}
public sealed record ServerEndpoint(Uri BaseAddress);
public static class SyncDefaults { public const int Protocol = 2; public const string Canonicalization = "mosaic-canonical-json-v2"; public const string DeviceId = "desktop-a"; public const string SchemaVersion = "2.0"; }
public interface ISyncApi
{
    event EventHandler? StateChanged;
    SyncState State { get; }
    Task<OperationResult<SyncRunSummary>> SynchronizeAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<SyncStatus>> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<BackupUploadResult>> UploadAsync(bool includeSettings, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncRunSummary>> UploadTasksAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<BackupSnapshotDto?>> RefreshLatestAsync(CancellationToken cancellationToken = default);
}
public sealed record BackupSnapshotDto(string SnapshotId, DateTimeOffset CreatedAtUtc, long ItemCount, long TotalBytes, long Cursor);
public sealed record BackupUploadResult(int TaskCount, int SettingCount, int AttachmentCount);
public sealed record RestoreSummary(int TaskCount, int SettingCount, int AttachmentCount);
public sealed record SyncState(bool IsBusy, BackupSnapshotDto? LatestSnapshot, RestoreSummary? LastRestore, int PendingOperations = 0, int ConflictCount = 0);
public static class SyncErrorCodeCompatibility
{
    public const string NetworkUnavailable = "SYNC_NETWORK";
    public const string ServerUntrusted = "SYNC_SERVER_UNTRUSTED";
}
