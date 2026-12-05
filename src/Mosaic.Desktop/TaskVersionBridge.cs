using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop;

internal sealed class TaskVersionBridge(Func<ITaskVersionApi?> resolve) : ITaskVersionApi
{
    public Task<OperationResult<bool>> RefreshForEditAsync(Guid id, CancellationToken token = default) =>
        resolve()?.RefreshForEditAsync(id, token) ?? Task.FromResult(OperationResult<bool>.Success(false));

    public Task<OperationResult<TaskSyncRecord>> ReadVersionAsync(Guid id, long? version, CancellationToken token = default) =>
        resolve()?.ReadVersionAsync(id, version, token) ?? Task.FromResult(OperationResult<TaskSyncRecord>.Failure(
            new(ErrorCodes.CapabilityUnavailable, "任务历史暂不可用。")));
}
