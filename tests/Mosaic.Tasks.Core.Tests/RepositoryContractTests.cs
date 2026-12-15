using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Core;
using Mosaic.TestSupport;

namespace Mosaic.Tasks.Core.Tests;

public sealed class RepositoryContractTests
{
    private sealed class Gate : IModuleExecutionGate, IDisposable
    {
        private bool _active;
        public void Activate() => _active = true;
        public IDisposable? TryEnter() => _active ? this : null;
        public Task StopAsync() { _active = false; return Task.CompletedTask; }
        public void Dispose() { }
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero); }
    private sealed class Ids : IIdGenerator { public Guid NewId() => Guid.NewGuid(); }
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string correlationId, Exception exception) { } }

    private static async Task<TasksModule> Start(MemoryTaskRepository repository)
    {
        var module = new TasksModule(new(repository, new Clock(), new Ids(), new Gate(), new Diagnostics()));
        await module.ActivateAsync();
        return module;
    }

    [Fact]
    public async Task CreateTask_with_planned_date_round_trips()
    {
        await using var module = await Start(new());
        var planned = new DateOnly(2026, 12, 24);

        var dated = (await module.Api.CreateAsync(new("带日期", "") { PlannedDateUtc = planned })).Value;
        Assert.Equal(planned, dated.PlannedDateUtc);

        var reloaded = (await module.Api.GetAsync(dated.Id)).Value;
        Assert.Equal(planned, reloaded.PlannedDateUtc);

        var undated = (await module.Api.CreateAsync(new("无日期", ""))).Value;
        Assert.Null(undated.PlannedDateUtc);

        var listed = (await module.Api.ListAsync(new())).Value;
        Assert.Equal(planned, listed.Single(task => task.Id == dated.Id).PlannedDateUtc);
        Assert.Null(listed.Single(task => task.Id == undated.Id).PlannedDateUtc);
    }
}
