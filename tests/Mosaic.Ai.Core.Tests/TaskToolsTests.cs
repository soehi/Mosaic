using System.Text.Json;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Ai.Core.Tests;

public sealed class TaskToolsTests
{
    private static readonly Guid ArchivedId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ActiveId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class FakeTasksApi : ITasksApi
    {
        private readonly Dictionary<Guid, TaskItemDto> _tasks;
        public List<TaskQuery> Queries { get; } = [];
        public List<SetTaskArchivedRequest> ArchiveRequests { get; } = [];
        public List<UpdateTaskRequest> UpdateRequests { get; } = [];
        public List<DeleteTaskRequest> DeleteRequests { get; } = [];

        public FakeTasksApi(params TaskItemDto[] tasks) => _tasks = tasks.ToDictionary(task => task.Id);

        private static OperationResult<T> Fail<T>(string code, string message) => OperationResult<T>.Failure(new(code, message));

                public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<TaskItemDto>(ErrorCodes.ValidationFailed, "not used"));
        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            _tasks.TryGetValue(id, out var task)
                ? Task.FromResult(OperationResult<TaskItemDto>.Success(task))
                : Task.FromResult(Fail<TaskItemDto>(ErrorCodes.NotFound, "任务不存在。"));
        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            IEnumerable<TaskItemDto> items = _tasks.Values;
            items = query.ArchiveScope switch
            {
                TaskArchiveScope.Archived => items.Where(task => task.ArchivedAtUtc is not null),
                TaskArchiveScope.All => items,
                _ => items.Where(task => task.ArchivedAtUtc is null)
            };
            return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(items.ToArray()));
        }
        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<TaskCountsDto>(ErrorCodes.ValidationFailed, "not used"));
        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default)
        {
            UpdateRequests.Add(request);
            if (!_tasks.TryGetValue(request.Id, out var task)) return Task.FromResult(Fail<TaskItemDto>(ErrorCodes.NotFound, "任务不存在。"));
            var updated = task with { Title = request.Title ?? task.Title, Notes = request.Notes ?? task.Notes, Revision = task.Revision + 1 };
            _tasks[request.Id] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<TaskItemDto>(ErrorCodes.ValidationFailed, "not used"));
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default)
        {
            ArchiveRequests.Add(request);
            if (!_tasks.TryGetValue(request.Id, out var task)) return Task.FromResult(Fail<TaskItemDto>(ErrorCodes.NotFound, "任务不存在。"));
            var updated = task with { ArchivedAtUtc = request.IsArchived ? DateTimeOffset.UtcNow : null, Revision = task.Revision + 1 };
            _tasks[request.Id] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }
        public Task<OperationResult<TaskItemDto>> SetPlannedDateAsync(Guid id, DateOnly? plannedDateUtc, long expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<TaskItemDto>(ErrorCodes.ValidationFailed, "not used"));
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default)
        {
            DeleteRequests.Add(request);
            _tasks.Remove(request.Id);
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<TaskConstraintsDto>(ErrorCodes.ValidationFailed, "not used"));
    }

    private static string Args(params (string Key, object? Value)[] items)
    {
        var json = new Dictionary<string, object?>();
        foreach (var (key, value) in items) json[key] = value?.ToString();
        return JsonSerializer.Serialize(json);
    }

    private static AiChatModule Module(FakeTasksApi tasks) => new(new(new FakeSettingsApi(new Dictionary<string, object?>()), new RecordingDiagnostics(), null, null, tasks));

    private static async Task<string> RunTool(FakeTasksApi tasks, string name, string arguments)
    {
        var method = typeof(AiChatModule).GetMethod("ExecuteToolAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var files = new Dictionary<string, string>();
        var result = await (Task<(string Activity, string Result)>)method.Invoke(Module(tasks), [files, name, arguments, CancellationToken.None])!;
        return result.Activity + "|" + result.Result;
    }

    [Fact]
    public async Task List_tasks_reads_archived_tasks_when_asked()
    {
        var tasks = new FakeTasksApi(Archived(), Active());

        await RunTool(tasks, "list_tasks", """{"archive":"archived"}""");

        var query = Assert.Single(tasks.Queries);
        Assert.Equal(TaskArchiveScope.Archived, query.ArchiveScope);
        var listed = await tasks.ListAsync(query);
        Assert.Equal(ArchivedId, Assert.Single(listed.Value).Id);
    }

    [Fact]
    public async Task Archive_and_restore_round_trip()
    {
        var tasks = new FakeTasksApi(Active());

        var archived = await RunTool(tasks, "archive_task", Args(("id", ActiveId)));
        Assert.StartsWith("已归档任务：|", archived);
        Assert.True(Assert.Single(tasks.ArchiveRequests).IsArchived);

        var restored = await RunTool(tasks, "restore_task", Args(("id", ActiveId)));
        Assert.StartsWith("已恢复任务：|", restored);
        Assert.False(tasks.ArchiveRequests[1].IsArchived);
    }

    [Fact]
    public async Task Archived_tasks_can_be_updated_and_deleted()
    {
        var tasks = new FakeTasksApi(Archived());

        var updated = await RunTool(tasks, "update_task", Args(("id", ArchivedId), ("title", "新标题")));
        Assert.StartsWith("已更新任务：新标题|", updated);
        Assert.Contains("新标题", updated);
        Assert.Equal(ArchivedId, Assert.Single(tasks.UpdateRequests).Id);

        var deleted = await RunTool(tasks, "delete_task", Args(("id", ArchivedId)));
        Assert.StartsWith("已删除任务：新标题|", deleted);
        Assert.Equal(ArchivedId, Assert.Single(tasks.DeleteRequests).Id);
    }

    private static TaskItemDto Archived() => new(ArchivedId, "已归档任务", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1) { ArchivedAtUtc = DateTimeOffset.UtcNow };
    private static TaskItemDto Active() => new(ActiveId, "进行中的任务", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
}
