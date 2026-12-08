using Mosaic.Contracts;

namespace Mosaic.Tasks.Contracts;

public sealed record TaskSyncAttachment(string Id, string FileName, string StoredPath, long SizeBytes, DateTimeOffset AddedAtUtc, string? Sha256 = null, bool Deleted = false, long ServerRevision = 0);
public sealed record TaskSyncRecord(TaskItemDto Task, bool Deleted, long ServerRevision, string? SourceOperation, IReadOnlyList<TaskSyncAttachment> Attachments, string? BaseProofJson = null, string? SnapshotId = null)
{
    /// <summary>
    /// <see cref="Attachments"/> 是否来自完整清单（任务载荷的 attachments 数组、快照的 attachments_json
    /// 或服务端当前项）。只有为 true 时投影才允许按清单删除本地附件；历史/迁移记录缺该属性时必须
    /// 按“未传输附件元数据”兜底，保留本地投影。
    /// </summary>
    public bool AttachmentsAuthoritative { get; init; }
}
public sealed record TaskSyncPending(string OperationId, string Kind, string Key, string PayloadJson, string? BaseProofJson, int Attempts, DateTimeOffset CreatedAtUtc, bool Deleted = false, string? FrozenCommandJson = null, string? FrozenAccount = null);

/// <summary>Task data-plane API; changes and durable outbox writes commit together.</summary>
public interface ITaskSyncApi
{
    Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ExportAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<IReadOnlyList<TaskSyncPending>>> PendingAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<long>> CursorAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<string?>> EpochAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> MarkPushedAsync(string operationId, long serverRevision, CancellationToken cancellationToken = default);
    Task<OperationResult> ApplyAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken = default);
    Task<OperationResult> ReplaceAllAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, CancellationToken cancellationToken = default);
}
