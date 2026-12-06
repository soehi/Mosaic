using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Tasks.Persistence.Contracts;

/// <summary>Local v2 sync state and durable outbox. Implemented by the task storage module.</summary>
public interface ILocalSyncStore
{
    Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ListPendingAsync(CancellationToken cancellationToken = default);
    /// <summary>Replaces a pending outbox entry's operation id in place (used to migrate legacy-format ids to the canonical 128-bit hex form).</summary>
    Task<OperationResult> RenamePendingAsync(string oldOperationId, string newOperationId, CancellationToken cancellationToken = default);
    Task<OperationResult> FreezePendingCommandAsync(string operationId, string commandJson, string account, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskSyncRecord?>> GetItemAsync(string kind, string key, CancellationToken cancellationToken = default);
    Task<OperationResult<long>> GetCursorAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<string?>> GetEpochAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> MarkPushedAsync(string operationId, long serverRevision, long? taskVersion, CancellationToken cancellationToken = default);
    /// <summary>
    /// 应用单条权威任务。默认强制重投影（供附件冲突恢复重建基线使用）；<paramref name="respectPendingOutbox"/>
    /// 为 true 时必须遵守 outbox 跳过/冲突语义：该任务仍有待发编辑时不得覆盖本地投影，只记一次冲突。
    /// </summary>
    Task<OperationResult> ApplyCurrentTaskAsync(TaskSyncRecord record, string epoch, CancellationToken cancellationToken = default, bool respectPendingOutbox = false) =>
        Task.FromResult(OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "存储不支持单任务同步。")));
    Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken = default);
    /// <summary>Rebuilds the local projection from a server snapshot at <paramref name="cursor"/>; the durable outbox is preserved.</summary>
    Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default);
    Task<OperationResult<int>> ConflictsAsync(CancellationToken cancellationToken = default);
    /// <summary>Stages the snapshot with its epoch/cursor pair so the commit can verify both before writing.</summary>
    Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default);
    /// <summary>Commits the staged snapshot with the same epoch/cursor pair; the durable outbox is preserved.</summary>
    Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, SettingsRestoreOperation? settings, ISettingsRestoreTransaction? settingsRestore, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional <see cref="ILocalSyncStore"/> capability: an outbox entry whose local item no longer
/// exists cannot be rebuilt from local state. The store must move it into a terminal, user-visible
/// conflict record and drop it from the durable queue so later synchronization rounds can proceed.
/// </summary>
public interface ISyncOutboxQuarantine
{
    Task<OperationResult> QuarantinePendingAsync(TaskSyncPending pending, string reason, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional <see cref="ILocalSyncStore"/> capability: persist a retryable failed command's attempt
/// count to <c>sync_outbox.attempts</c> so the exponential backoff survives a process restart. When
/// the store does not implement it the sync engine falls back to in-process accounting and never
/// drops the local queue item. The desktop SQLite storage implements this interface.
/// </summary>
public interface ISyncOutboxRetry
{
    Task<OperationResult> IncrementAttemptsAsync(string operationId, int attempts, CancellationToken cancellationToken = default);
}
