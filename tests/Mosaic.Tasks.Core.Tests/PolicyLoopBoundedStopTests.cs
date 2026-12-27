using System.Reflection;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Core;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Tasks.Core.Tests;

public sealed class PolicyLoopBoundedStopTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string correlationId, Exception exception) { } }

    public class HangingRepoProxy : DispatchProxy
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Entered.TrySetResult();
            var resultType = targetMethod!.ReturnType.GetGenericArguments()[0];
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(resultType))!;
            return source.GetType().GetProperty("Task")!.GetValue(source);
        }
    }

    private sealed class StubTasksApi : ITasksApi
    {
        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult<TaskItemDto>.Failure(new(ErrorCodes.Conflict, "never")));
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Archive_loop_stuck_in_repository_still_stops_and_applies_within_timeout()
    {
        var proxy = DispatchProxy.Create<ITaskRepository, HangingRepoProxy>();
        var entered = ((HangingRepoProxy)(object)proxy).Entered;
        var core = typeof(TasksModule).Assembly;
        var archiveType = core.GetType("Mosaic.Tasks.Core.Internal.TaskAutoArchive", true)!;
        var archive = Activator.CreateInstance(archiveType, proxy, new StubTasksApi(), TimeProvider.System, new Diagnostics())!;
        var apply = archiveType.GetMethod("ApplyAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var setDelay = archiveType.GetMethod("SetDelayAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)apply.Invoke(archive, [new Dictionary<string, object?> { ["tasks.archive.autoEnabled"] = true, ["tasks.archive.delayDays"] = 1 }])!;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 归档循环卡在仓储查询里且不响应取消；禁用必须在约 2s 的有界窗口内返回。
        var started = DateTimeOffset.UtcNow;
        await ((Task)setDelay.Invoke(archive, [0])!).WaitAsync(TimeSpan.FromSeconds(6));
        var elapsed = DateTimeOffset.UtcNow - started;

        Assert.True(elapsed >= TimeSpan.FromMilliseconds(1500) && elapsed < TimeSpan.FromSeconds(5), $"实际停止耗时 {elapsed}");
        Assert.Equal(0, (int)archiveType.GetField("_delayDays", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(archive)!);
        Assert.Null(archiveType.GetField("_cancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(archive));
    }
}
