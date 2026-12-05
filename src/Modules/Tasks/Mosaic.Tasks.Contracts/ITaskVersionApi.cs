using Mosaic.Contracts;

namespace Mosaic.Tasks.Contracts;

public interface ITaskVersionApi
{
    Task<OperationResult<bool>> RefreshForEditAsync(Guid taskId, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskSyncRecord>> ReadVersionAsync(Guid taskId, long? version, CancellationToken cancellationToken = default);
}
