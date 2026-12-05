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
    Task<OperationResult> ApplyCurrentTaskAsync(TaskSyncRecord record, string epoch, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "存储不支持单任务同步。")));
    Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken = default);
    Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, CancellationToken cancellationToken = default);
    Task<OperationResult<int>> ConflictsAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, CancellationToken cancellationToken = default);
    Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, SettingsRestoreOperation? settings, ISettingsRestoreTransaction? settingsRestore, CancellationToken cancellationToken = default);
}
