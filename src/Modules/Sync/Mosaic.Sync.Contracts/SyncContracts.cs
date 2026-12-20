using System.Text.Json;
using Mosaic.Contracts;

namespace Mosaic.Sync.Contracts;

public static class SyncItemKinds { public const string Task = "task"; public const string Setting = "setting"; }
public static class SyncErrorCodes
{
    public const string NotSignedIn = "SYNC_NOT_SIGNED_IN";
    public const string Disabled = "SYNC_DISABLED";
    public const string Conflict = "SYNC_CONFLICT";
    public const string NetworkUnavailable = TransportErrorCodes.NetworkUnavailable;
    public const string ServerUntrusted = "SYNC_SERVER_UNTRUSTED";
    /// <summary>快照不可用于恢复；与移动端（mobile-android SyncEngine.kt:351）使用同一码值。</summary>
    public const string SnapshotInvalid = "sync.snapshot_invalid";
    public const string SettingsInvalid = "SYNC_SETTINGS_INVALID";
    public const string CursorReset = "SYNC_CURSOR_RESET";
    public const string CursorInvalid = "sync.cursor_invalid";
    public const string ClientUpdateRequired = "SYNC_CLIENT_UPDATE_REQUIRED";
    /// <summary>请求超时：结果未知，必须按 operationId 对账而不是直接重发。</summary>
    public const string RequestTimeout = TransportErrorCodes.RequestTimeout;
    /// <summary>服务端 5xx：结果未知，必须按 operationId 对账而不是直接重发。</summary>
    public const string ServerUnavailable = TransportErrorCodes.ServerUnavailable;
    /// <summary>GET /v1/sync/commands/{operationId} 的 404：服务端确实没有该 operationId 的回执。</summary>
    public const string CommandNotFound = "sync.command_not_found";
    public const string InvalidResponse = "SYNC_INVALID_RESPONSE";
}
public sealed record SyncAttachmentRef(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, string AddedAtUtc, bool Deleted, long ServerRevision = 0);
public sealed record SyncAttachmentChange(string Id, long BaseServerRevision, bool? Deleted, JsonElement? Payload);
/// <summary>GET /v1/attachments 的条目；sha256 为服务端已提交字节的小写十六进制。</summary>
public sealed record SyncAttachmentManifestItem(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, DateTimeOffset CreatedAtUtc);
/// <summary>账号级附件清单与配额；客户端上传前用 usageBytes/quotaBytes 预检。</summary>
public sealed record SyncAttachmentManifest(IReadOnlyList<SyncAttachmentManifestItem> Items, long UsageBytes, long QuotaBytes, long MaxBytes);
/// <summary>PUT /v1/attachments/{id} 的提交结果；duplicate=true 表示同 id 同 hash 已存在。</summary>
public sealed record SyncAttachmentUploadResult(bool Duplicate);
public sealed record SyncCommand(int Protocol, string DeviceId, string Kind, string Key, JsonElement? Payload, bool Deleted,
    long BaseServerRevision, long ClientRevision, string ClientOperationId, string IdempotencyKey, JsonElement? BaseProof, IReadOnlyList<SyncAttachmentChange> Attachments);
public sealed record SyncAuthoritative(string Kind, string Key, long ServerRevision, bool Deleted, JsonElement? Payload, IReadOnlyList<SyncAttachmentRef> Attachments, long Revision = 0)
{
    public IReadOnlyList<SyncAttachmentRef> AttachmentList => Attachments ?? [];
}
public sealed record SyncConflict(string Kind, string Key, long BaseServerRevision, SyncAuthoritative Current);
public sealed record SyncReceipt(string OperationId, string RequestSha256, string Outcome, long ServerRevision, string Cursor, string AckCursor, JsonElement? Change, IReadOnlyList<JsonElement> Changes);
public sealed record SyncCommandResult(int Protocol, string Outcome, bool Replayed, SyncReceipt Receipt, string Cursor, string AckCursor, IReadOnlyList<SyncAuthoritative> Changes, JsonElement? Change, string Epoch);
public sealed record SyncCapabilities(int Protocol, int MinClientProtocol, string Epoch, string MigrationState, IReadOnlyList<string> Features, bool LegacyWritesAccepted, string ServerVersion);
public sealed record SyncSnapshot(string SnapshotId, long Sequence, string Epoch, string Cursor, string Floor, IReadOnlyList<SyncAuthoritative> Items, IReadOnlyList<SyncAttachmentRef> Attachments, IReadOnlyDictionary<string, object?>? Settings = null);
public sealed record SyncPage(IReadOnlyList<SyncAuthoritative> Items, long NextCursor, bool HasMore, long Floor, string Epoch, string? SnapshotId = null);
public sealed record SyncStatus(bool IsRunning, int PendingOperations, int ConflictCount, long Cursor, string? Epoch, DateTimeOffset? LastAttemptAtUtc, DateTimeOffset? LastSuccessAtUtc, string? LastError);
/// <summary>
/// GET /v1/sync/state 的轻量状态标记（N24）：只含 protocol/epoch/cursor/lastChangeAtUtc，
/// 不含任何任务或附件 payload。cursor 是与 pull 及回执 ackCursor 同源的十进制字符串；
/// 新账号无 epoch 行时服务端返回 epoch=""、cursor="0"、lastChangeAtUtc=null。
/// </summary>
public sealed record SyncServerState(int Protocol, string Epoch, string Cursor, DateTimeOffset? LastChangeAtUtc);
public sealed record SyncRunSummary(int Pushed, int Pulled, int Conflicts, bool ResetRequired, string? Detail = null);
public sealed record SyncMigrationResult(string Epoch, int Imported, int Conflicts, int Unchanged, bool MigrationRequired);
public sealed record SyncItemResponse(SyncAuthoritative Item, string? Epoch);
/// <summary>
/// 服务端 GET /v1/sync/migrations/conflicts 的条目：账户仍处于迁移接管期、等待收敛的冲突。
/// 字段与 server/src/Mosaic.Server/Sync/SyncService.cs 的 SyncConflict 序列化形状逐字对应
/// （kind,key,baseServerRevision,current,source,provenance,conflictId,localIntent,localClientRevision）。
/// </summary>
public sealed record SyncMigrationConflict(string Kind, string Key, long BaseServerRevision, SyncAuthoritative? Current,
    string? Source, string? Provenance, string ConflictId, JsonElement? LocalIntent, long? LocalClientRevision);
public interface ISyncTransport
{
    Task<OperationResult<SyncItemResponse>> GetTaskAsync(ServerEndpoint endpoint, string accessToken, Guid taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<SyncItemResponse>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持按任务读取。")));
    Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default);
    /// <summary>GET /v1/sync/state 的轻量状态标记；不支持的传输返回 CapabilityUnavailable（既有 fake 不受影响）。</summary>
    Task<OperationResult<SyncServerState>> GetStateAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<SyncServerState>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持查询同步状态。")));
    Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint endpoint, string accessToken, string deviceId, SyncCommand command, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint endpoint, string accessToken, string deviceId, string after, string epoch, int limit, CancellationToken cancellationToken = default);
    Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, CancellationToken cancellationToken = default);
    /// <summary>Triggers the controlled import of an archived legacy desktop snapshot into the authoritative v2 state.</summary>
    Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint endpoint, string accessToken, string archiveId, CancellationToken cancellationToken = default);
    /// <summary>Uploads the local task list as a legacy full snapshot (the server isolates and archives it verbatim for migration).</summary>
    Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, object[] items, CancellationToken cancellationToken = default);
    /// <summary>Reads a v2 snapshot from GET /v1/sync/snapshots/{id}; /v1/backups/{id} is legacy-only.</summary>
    Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint endpoint, string accessToken, string snapshotId, CancellationToken cancellationToken = default);
    /// <summary>Reads the still-pending migration takeover conflicts from GET /v1/sync/migrations/conflicts.</summary>
    Task<OperationResult<IReadOnlyList<SyncMigrationConflict>>> GetMigrationConflictsAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<IReadOnlyList<SyncMigrationConflict>>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持读取迁移冲突。")));
    /// <summary>账号附件清单（GET /v1/attachments），上传前用于去重与配额预检。</summary>
    Task<OperationResult<SyncAttachmentManifest>> GetAttachmentManifestAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<SyncAttachmentManifest>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持附件清单。")));
    /// <summary>上传附件原始字节（PUT /v1/attachments/{id}?taskId=&amp;fileName=，头 X-Mosaic-Sha256）。</summary>
    Task<OperationResult<SyncAttachmentUploadResult>> UploadAttachmentAsync(ServerEndpoint endpoint, string accessToken, Guid attachmentId, Guid taskId,
        string fileName, string sha256, long sizeBytes, Stream content, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<SyncAttachmentUploadResult>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持附件上传。")));
    /// <summary>下载附件原始字节（GET /v1/attachments/{id}）：写 destination.part，校验长度与 SHA-256 后原子改名。</summary>
    Task<OperationResult> DownloadAttachmentAsync(ServerEndpoint endpoint, string accessToken, Guid attachmentId,
        string destinationPath, string expectedSha256, long expectedSizeBytes, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "同步传输不支持附件下载。")));
}
public sealed record ServerEndpoint(Uri BaseAddress);

/// <summary>
/// `sync.stream`（服务端 N5）的 wire 常量：通知帧只携带 epoch/cursor/keys 提示，
/// 数据仍然通过既有 HTTP 同步端点拉取，丢帧不会丢数据。
/// </summary>
public static class SyncStreamProtocol
{
    public const string Path = "/v1/sync/stream";
    public const string Feature = "stream";
    public const int Version = 1;
}

/// <summary>服务端 WebSocket 关闭码约定；其余关闭码按可恢复断线处理。</summary>
public static class SyncStreamCloseCodes
{
    public const int Normal = 1000;
    public const int GoingAway = 1001;
    public const int TokenInvalid = 4001;
    public const int ProtocolUnsupported = 4002;
}

/// <summary>hello / change / ping / error 四种服务端帧（camelCase JSON，见 SyncStreamHub）。</summary>
public abstract record SyncStreamFrame
{
    public sealed record Hello(int Protocol, string Epoch, long Cursor, IReadOnlyList<string> Features, string ServerVersion) : SyncStreamFrame;
    public sealed record Change(string Epoch, long Cursor, IReadOnlyList<string> Keys, string OriginDeviceId, string At) : SyncStreamFrame;
    public sealed record Ping(string At) : SyncStreamFrame;
    public sealed record Error(string Code) : SyncStreamFrame;
}

/// <summary>
/// 实时同步传输能力：仅在 capabilities.features 含 "stream" 时连接。与 <see cref="ISyncTransport"/>
/// 由同一实例实现，Core 通过运行时能力探测装配，不需要新增模块依赖。
/// </summary>
public interface ISyncStreamClient
{
    /// <summary>询问服务端是否声明 `stream`；失败代表传输错误（可重试），不表示不支持。</summary>
    Task<OperationResult<bool>> SupportsStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default);
    /// <summary>完成 WebSocket 升级（握手带 Bearer）；失败时不产生连接对象。</summary>
    Task<OperationResult<ISyncStreamConnection>> ConnectStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default);
}

/// <summary>一条已升级的实时连接。<see cref="ReceiveAsync"/> 返回 null 表示对端关闭，关闭码见 <see cref="CloseCode"/>。</summary>
public interface ISyncStreamConnection : IAsyncDisposable
{
    int? CloseCode { get; }
    ValueTask<SyncStreamFrame?> ReceiveAsync(CancellationToken cancellationToken = default);
    Task SendPongAsync(CancellationToken cancellationToken = default);
}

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
    public const string NetworkUnavailable = TransportErrorCodes.NetworkUnavailable;
    public const string ServerUntrusted = "SYNC_SERVER_UNTRUSTED";
}
