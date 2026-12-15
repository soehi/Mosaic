using Mosaic.Contracts;

namespace Mosaic.Tasks.Contracts;

public sealed record TaskItemDto(Guid Id, string Title, string Notes, bool IsCompleted, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, long Revision)
{
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public DateTimeOffset? ArchivedAtUtc { get; init; }
    public DateTimeOffset? RestoredAtUtc { get; init; }
    public bool IsArchived => ArchivedAtUtc.HasValue;
    public long AttachmentCount { get; init; }
    public bool HasAttachments => AttachmentCount > 0;
    /// <summary>
    /// 本地日历编排的计划日期（只含日历日，不含时间）。仅桌面端本地 SQLite 保存，
    /// 不写入同步 outbox payload，也不进入服务端/Android 契约。
    /// </summary>
    public DateOnly? PlannedDateUtc { get; init; }
}
public enum TaskFilter { All, Open, Completed }
public enum TaskSortOrder { CreatedDesc, CreatedAsc, TitleAsc, TitleDesc }
public enum TaskArchiveScope { Active, Archived, All }
public sealed record TaskQuery(TaskFilter Filter = TaskFilter.All, TaskSortOrder SortOrder = TaskSortOrder.CreatedDesc)
{
    public TaskArchiveScope ArchiveScope { get; init; }
    /// <summary>最多返回多少行；0 表示不限制。预览列表只按第一页取数，计数用 <see cref="ITasksApi.CountAsync"/>。</summary>
    public int Limit { get; init; }
    /// <summary>跳过的行数，仅在 <see cref="Limit"/> 大于 0 时生效。</summary>
    public int Offset { get; init; }
    /// <summary>列表行只显示标题与状态；备注由编辑器和详情通过 GetAsync 读取。默认保留备注以免影响导出。</summary>
    public bool IncludeNotes { get; init; } = true;
}

/// <summary>与筛选条件一致的聚合计数：总行数与未完成行数。</summary>
public sealed record TaskCountsDto(int Total, int Open);
public sealed record TaskConstraintsDto(int TitleMaxCharacters, int NotesMaxCharacters, bool TitleRequired, bool DefaultCompleted, long RevisionStart,
    int AttachmentMaxFileMegabytes, int AttachmentMaxPerTask);
public sealed record CreateTaskRequest(string Title, string Notes, bool IsCompleted = false)
{
    /// <summary>新建任务时写入的本地计划日期；null 表示无日期。</summary>
    public DateOnly? PlannedDateUtc { get; init; }
}
public sealed record UpdateTaskRequest(Guid Id, string Title, string Notes, long ExpectedRevision)
{
    /// <summary>本次更新要写入的本地计划日期；仅在 <see cref="PlannedDateSpecified"/> 为 true 时生效，避免普通编辑清掉日期。</summary>
    public DateOnly? PlannedDateUtc { get; init; }
    /// <summary>是否在本次更新中改写计划日期；true 且 <see cref="PlannedDateUtc"/> 为 null 表示清除日期。</summary>
    public bool PlannedDateSpecified { get; init; }
}
public sealed record SetTaskCompletedRequest(Guid Id, bool IsCompleted, long ExpectedRevision);
public sealed record SetTaskArchivedRequest(Guid Id, bool IsArchived, long ExpectedRevision);
public sealed record DeleteTaskRequest(Guid Id, long ExpectedRevision);

public interface ITasksApi
{
    Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default);
    /// <summary>按同一筛选与归档范围计数，不受分页限制。</summary>
    Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default);
    /// <summary>
    /// 设置或清除任务的本地计划日期（仅桌面端本地保存，不进入同步 payload）。
    /// 携带 <paramref name="expectedRevision"/>：Revision 已过期返回 Conflict，成功则 Revision 递增并发布任务变更。
    /// 默认实现供包装 <see cref="ITasksApi"/> 的装饰器转发（先读快照再按原 Revision 提交更新）；
    /// 直接实现本接口的 GuardedTasksApi 覆写为 TaskService.SetPlannedDateAsync。
    /// </summary>
    async Task<OperationResult<TaskItemDto>> SetPlannedDateAsync(Guid id, DateOnly? plannedDateUtc, long expectedRevision, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (!current.IsSuccess) return current;
        return await UpdateAsync(new UpdateTaskRequest(current.Value.Id, current.Value.Title, current.Value.Notes, expectedRevision)
        {
            PlannedDateUtc = plannedDateUtc,
            PlannedDateSpecified = true
        }, cancellationToken).ConfigureAwait(false);
    }
    Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default);
    Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default);
}
