using Mosaic.Contracts;
using Mosaic.Storage.Sqlite;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Core;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Tasks.Sqlite;
using Mosaic.TestSupport;

namespace Mosaic.Tasks.Contract.Tests;

public sealed class RepositoryContractTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string id, Exception ex) { } }
    private sealed class Gate : IModuleExecutionGate
    {
        private bool _active;
        public void Activate() => _active = true;
        public IDisposable? TryEnter() => _active ? new Lease() : null;
        public Task StopAsync() { _active = false; return Task.CompletedTask; }
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero); }
    private sealed class Ids : IIdGenerator { public Guid NewId() => Guid.NewGuid(); }
    private sealed class NoAttachments : ITaskAttachmentRepository
    {
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListByTaskAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success([]));
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success([]));
        public Task<OperationResult> InsertAsync(TaskAttachmentDto attachment, string storedPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskAttachmentDto?>> FindAsync(Guid attachmentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskAttachmentDto?>.Success(null));
        public Task<OperationResult<string?>> FindStoredPathAsync(Guid attachmentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<string?>.Success(null));
        public Task<OperationResult> DeleteAsync(Guid attachmentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListExpiredArchivedAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success([]));
        public Task<OperationResult<long>> CountByTaskAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<long>.Success(0));
        public Task<OperationResult<IReadOnlyDictionary<Guid, long>>> CountsByTasksAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<Guid, long>>.Success(new Dictionary<Guid, long>()));
    }

    private static async Task<TasksModule> CreateTasksAsync(ITaskRepository repository, bool decorated)
    {
        var module = new TasksModule(new TasksDependencies(repository, new Clock(), new Ids(), new Gate(), new Diagnostics(),
            AttachmentRepository: decorated ? new NoAttachments() : null));
        await module.ActivateAsync();
        return module;
    }
    private static async Task<bool> WaitForChangeAsync(System.Collections.Concurrent.ConcurrentQueue<TaskChange> changes, Func<TaskChange, bool> predicate)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (changes.Any(predicate)) return true;
            await Task.Delay(10);
        }
        return false;
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repository_contract_pages_projects_and_counts_rows(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), "Mosaic-tests", Guid.NewGuid() + ".sqlite");
        await using var storage = new SqliteModule(new(path), new Diagnostics());
        ITaskRepository repo;
        TasksSqliteModule? adapter = null;
        if (sqlite) { await storage.ActivateAsync(); adapter = new(storage.Session); await adapter.ActivateAsync(); repo = adapter.Repository; }
        else repo = new MemoryTaskRepository();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var items = Enumerable.Range(0, 5)
            .Select(index => new TaskItemDto(Guid.NewGuid(), $"任务 {index}", $"备注 {index}", index == 2, start.AddMinutes(index), start.AddMinutes(index), 1))
            .ToArray();
        foreach (var item in items) Assert.True((await repo.InsertAsync(item)).IsSuccess, item.Title);

        var page = await repo.QueryAsync(new(TaskFilter.All, TaskSortOrder.CreatedAsc) { Limit = 2, Offset = 1, IncludeNotes = false });
        Assert.Equal(new[] { items[1].Id, items[2].Id }, page.Value.Select(task => task.Id).ToArray());
        Assert.All(page.Value, task => Assert.Equal("", task.Notes));

        var all = await repo.QueryAsync(new(TaskFilter.All, TaskSortOrder.CreatedAsc) { IncludeNotes = false });
        Assert.Equal(5, all.Value.Count);
        Assert.All(all.Value, task => Assert.Equal("", task.Notes));

        Assert.Equal(new TaskCountsDto(5, 4), (await repo.QueryCountsAsync(new())).Value);
        Assert.Equal(new TaskCountsDto(1, 0), (await repo.QueryCountsAsync(new(TaskFilter.Completed))).Value);
        if (adapter is not null) await adapter.DisposeAsync();
        await storage.StopAsync();
        if (sqlite) File.Delete(path);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repository_contract_supports_sort_filter_atomic_version_and_delete(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), "Mosaic-tests", Guid.NewGuid() + ".sqlite");
        await using var storage = new SqliteModule(new(path), new Diagnostics());
        ITaskRepository repo;
        TasksSqliteModule? adapter = null;
        if (sqlite) { await storage.ActivateAsync(); adapter = new(storage.Session); await adapter.ActivateAsync(); repo = adapter.Repository; }
        else repo = new MemoryTaskRepository();
        var now = DateTimeOffset.UtcNow;
        var a = new TaskItemDto(Guid.Parse("00000000-0000-0000-0000-000000000002"), "中文 ' ; DROP TABLE tasks;", "notes", false, now, now, 1);
        var b = a with { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), IsCompleted = true };
        Assert.True((await repo.InsertAsync(a)).IsSuccess); Assert.True((await repo.InsertAsync(b)).IsSuccess);
        Assert.Null((await repo.FindAsync(Guid.NewGuid())).Value);
        Assert.Equal(a, (await repo.FindAsync(a.Id)).Value);
        Assert.Equal(new[] { b.Id, a.Id }, (await repo.QueryAsync(new())).Value.Select(t => t.Id));
        Assert.Single((await repo.QueryAsync(new(TaskFilter.Open))).Value);
        Assert.Single((await repo.QueryAsync(new(TaskFilter.Completed))).Value);
        var outcomes = await Task.WhenAll(repo.ReplaceAsync(a with { Title = "first", Revision = 2 }, 1), repo.ReplaceAsync(a with { Title = "second", Revision = 2 }, 1));
        Assert.Single(outcomes, r => r.IsSuccess); Assert.Single(outcomes, r => r.Error?.Code == ErrorCodes.Conflict);
        Assert.Equal(ErrorCodes.Conflict, (await repo.DeleteAsync(a.Id, 1)).Error?.Code);
        Assert.True((await repo.DeleteAsync(a.Id, 2)).IsSuccess);
        Assert.Equal(ErrorCodes.Conflict, (await repo.DeleteAsync(a.Id, 2)).Error?.Code);
        if (adapter is not null) await adapter.DisposeAsync();
        await storage.StopAsync();
        if (sqlite)
        {
            await using var reopened = new SqliteModule(new(path), new Diagnostics());
            await reopened.ActivateAsync();
            await using var mapped = new TasksSqliteModule(reopened.Session); await mapped.ActivateAsync();
            Assert.Equal(b, (await mapped.Repository.FindAsync(b.Id)).Value);
            await reopened.StopAsync();
            File.Delete(path);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repository_contract_round_trips_local_planned_date(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), "Mosaic-tests", Guid.NewGuid() + ".sqlite");
        await using var storage = new SqliteModule(new(path), new Diagnostics());
        ITaskRepository repo;
        TasksSqliteModule? adapter = null;
        if (sqlite) { await storage.ActivateAsync(); adapter = new(storage.Session); await adapter.ActivateAsync(); repo = adapter.Repository; }
        else repo = new MemoryTaskRepository();
        var plan = new DateOnly(2026, 12, 18);
        var start = DateTimeOffset.UtcNow;
        var task = new TaskItemDto(Guid.NewGuid(), "有日期的任务", "备注", false, start, start, 1) { PlannedDateUtc = plan };
        Assert.True((await repo.InsertAsync(task)).IsSuccess);
        Assert.Equal(plan, (await repo.FindAsync(task.Id)).Value!.PlannedDateUtc);
        // 列表投影（不含备注）同样保留日期。
        var page = await repo.QueryAsync(new(TaskFilter.All, TaskSortOrder.CreatedAsc) { IncludeNotes = false });
        Assert.Equal(plan, Assert.Single(page.Value).PlannedDateUtc);

        // 普通替换未显式清除时保留日期；显式置空时清除。
        Assert.True((await repo.ReplaceAsync(task with { Title = "改名一", Revision = 2 }, 1)).IsSuccess);
        Assert.Equal(plan, (await repo.FindAsync(task.Id)).Value!.PlannedDateUtc);
        Assert.True((await repo.ReplaceAsync(task with { Title = "改名一", Revision = 3, PlannedDateUtc = null }, 2)).IsSuccess);
        Assert.Null((await repo.FindAsync(task.Id)).Value!.PlannedDateUtc);
        Assert.True((await repo.ReplaceAsync(task with { Title = "改名一", Revision = 4, PlannedDateUtc = plan }, 3)).IsSuccess);

        if (adapter is not null)
        {
            // 备份恢复（全量替换）保留本地日期。
            var exported = (await repo.QueryAsync(new(TaskFilter.All, TaskSortOrder.CreatedAsc))).Value;
            Assert.Equal(plan, Assert.Single(exported).PlannedDateUtc);
            Assert.True((await adapter.TransferRepository.ReplaceAllAsync(exported)).IsSuccess);
            Assert.Equal(plan, (await repo.FindAsync(task.Id)).Value!.PlannedDateUtc);

            await adapter.DisposeAsync();
            await storage.StopAsync();
            await using var reopened = new SqliteModule(new(path), new Diagnostics());
            await reopened.ActivateAsync();
            await using var mapped = new TasksSqliteModule(reopened.Session); await mapped.ActivateAsync();
            Assert.Equal(plan, (await mapped.Repository.FindAsync(task.Id)).Value!.PlannedDateUtc);
            await reopened.StopAsync();
            File.Delete(path);
            return;
        }
        await storage.StopAsync();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetPlannedDate_api_sets_clears_and_guards_revision(bool decorated)
    {
        await using var module = await CreateTasksAsync(new MemoryTaskRepository(), decorated);
        var changes = new System.Collections.Concurrent.ConcurrentQueue<TaskChange>();
        using var capture = module.Changes.Subscribe(changes.Enqueue);
        var created = await module.Api.CreateAsync(new("日历任务", ""));
        Assert.True(created.IsSuccess, created.Error?.Message);
        var id = created.Value.Id;
        var plan = new DateOnly(2026, 12, 20);

        var set = await module.Api.SetPlannedDateAsync(id, plan, created.Value.Revision);
        Assert.True(set.IsSuccess, set.Error?.Message);
        Assert.Equal(plan, set.Value.PlannedDateUtc);
        Assert.True(set.Value.Revision > created.Value.Revision);
        Assert.True(await WaitForChangeAsync(changes, change => change.TaskId == id && change.Kind == TaskChangeKind.Updated));

        // 过期 Revision 必须返回 Conflict，不覆盖已写入的日期。
        var stale = await module.Api.SetPlannedDateAsync(id, null, created.Value.Revision);
        Assert.False(stale.IsSuccess);
        Assert.Equal(ErrorCodes.Conflict, stale.Error!.Code);
        Assert.Equal(plan, (await module.Api.GetAsync(id)).Value!.PlannedDateUtc);

        // 普通编辑（未显式携带日期）不得清掉本地日期。
        var edited = await module.Api.UpdateAsync(new(id, "日历任务改", "备注", set.Value.Revision));
        Assert.True(edited.IsSuccess, edited.Error?.Message);
        Assert.Equal(plan, edited.Value.PlannedDateUtc);

        // 用当前 Revision 清除日期。
        var clear = await module.Api.SetPlannedDateAsync(id, null, edited.Value.Revision);
        Assert.True(clear.IsSuccess, clear.Error?.Message);
        Assert.Null(clear.Value.PlannedDateUtc);
        Assert.True(clear.Value.Revision > edited.Value.Revision);
    }
}
