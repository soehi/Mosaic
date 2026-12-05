using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
namespace Mosaic.Sync.Core.Internal;
internal sealed class GuardedSyncApi(SyncService service, IModuleExecutionGate gate, IDiagnosticSink diagnostics, SyncOptions options) : ISyncApi, Mosaic.Tasks.Contracts.ITaskVersionApi
{
    public SyncState State => service.State;
    public event EventHandler? StateChanged { add => service.StateChanged += value; remove => service.StateChanged -= value; }
    private async Task<OperationResult<T>> Invoke<T>(Func<CancellationToken, Task<OperationResult<T>>> operation, CancellationToken token)
    {
        using var lease = gate.TryEnter();
        if (lease is null) return OperationResult<T>.Failure(new(ErrorCodes.CapabilityUnavailable, "同步功能尚未启用或正在关闭。"));
        try
        {
            var result = await operation(token).ConfigureAwait(false);
            if (!result.IsSuccess && result.Error is { } error)
                diagnostics.Report(Guid.NewGuid().ToString("N"), new InvalidOperationException("sync failure " + error.Code + ": " + error.Message));
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return OperationResult<T>.Failure(new(ErrorCodes.Canceled, "操作已取消。")); }
        catch (Exception exception)
        {
            var id = Guid.NewGuid().ToString("N"); diagnostics.Report(id, exception);
            return OperationResult<T>.Failure(new(ErrorCodes.InternalError, "同步操作未完成，请重试。", CorrelationId: id));
        }
    }
    public Task<OperationResult<bool>> RefreshForEditAsync(Guid taskId, CancellationToken token = default) => options.Enabled
        ? Invoke(t => service.RefreshTaskForEditAsync(taskId, t), token) : Task.FromResult(OperationResult<bool>.Success(false));
    public Task<OperationResult<Mosaic.Tasks.Contracts.TaskSyncRecord>> ReadVersionAsync(Guid taskId, long? version, CancellationToken token = default) =>
        Invoke(t => service.ReadTaskVersionAsync(taskId, version, t), token);

    public Task<OperationResult<SyncRunSummary>> SynchronizeAsync(CancellationToken token = default) => Invoke(service.SynchronizeAsync, token);
    public Task<OperationResult<SyncStatus>> GetStatusAsync(CancellationToken token = default) => Invoke(service.GetStatusAsync, token);
    public Task<OperationResult<BackupUploadResult>> UploadAsync(bool includeSettings, CancellationToken token = default) => Invoke(t => service.UploadAsync(includeSettings, t), token);
    public Task<OperationResult<SyncRunSummary>> UploadTasksAsync(CancellationToken token = default) => Invoke(service.UploadTasksAsync, token);
    public Task<OperationResult<RestoreSummary>> DownloadAndReplaceAsync(CancellationToken token = default) => Invoke(service.DownloadAndReplaceAsync, token);
    public Task<OperationResult<BackupSnapshotDto?>> RefreshLatestAsync(CancellationToken token = default) => Invoke(service.RefreshLatestAsync, token);
}
