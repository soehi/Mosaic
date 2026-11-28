using System.Text.Json;
using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Commands;

public enum CommandOutcome
{
    Applied = 0,
    Replayed,
    AlreadyApplied,
    Conflict,
    NotFound,
    NotReady,
    SessionExpired,
    Offline,
    RateLimited,
    ServerError,
    Protocol,
    Cancelled,
    Queued,
    Unknown,
    Rejected,
    CapabilityUnsupported,
}

public sealed record CommandResult(CommandOutcome Outcome, string Message)
{
    public bool IsSuccess => Outcome is CommandOutcome.Applied or CommandOutcome.Replayed or CommandOutcome.AlreadyApplied or CommandOutcome.Queued;
}

/// <summary>Persists user intent first; network acknowledgement is a separate state transition.</summary>
public sealed class TaskCommandService(IAccessTokenSource tokens, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<CommandResult> ExecuteAsync(
        IMosaicApi api,
        TaskProjection projection,
        Guid taskId,
        TaskAction action,
        string deviceId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(projection);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queued = await projection.EnqueueIntentAsync(taskId, action, deviceId, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (!queued.IsSuccess || queued.Outcome == CommandOutcome.AlreadyApplied)
            {
                return queued;
            }

            var transport = new MosaicSyncTransport(api, tokens);
            var coordinator = new SyncCoordinator(transport, _time);
            var result = await coordinator.PushThenPullAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
            var queue = await projection.GetQueueAsync(taskId, cancellationToken).ConfigureAwait(false);
            var task = await projection.FindAsync(taskId, cancellationToken).ConfigureAwait(false);
            return result.Outcome switch
            {
                SyncActionOutcome.Completed when queue is null => new CommandResult(CommandOutcome.Applied, action == TaskAction.Complete ? "任务已完成" : "任务已归档"),
                SyncActionOutcome.Completed or SyncActionOutcome.Queued => new CommandResult(CommandOutcome.Queued, Describe(task, queue)),
                SyncActionOutcome.Unknown => new CommandResult(CommandOutcome.Unknown, Describe(task, queue)),
                SyncActionOutcome.Conflict => new CommandResult(CommandOutcome.Conflict, "任务存在同步冲突，本地操作已保留"),
                SyncActionOutcome.SessionExpired => new CommandResult(CommandOutcome.SessionExpired, "会话已失效，操作已保存，请重新登录"),
                SyncActionOutcome.CapabilityUnsupported => new CommandResult(CommandOutcome.CapabilityUnsupported, "服务端不支持同步协议 v2，操作已保存"),
                SyncActionOutcome.RateLimited => new CommandResult(CommandOutcome.RateLimited, "同步已限流，操作已保存并稍后重试"),
                SyncActionOutcome.Rejected => new CommandResult(CommandOutcome.Rejected, "服务端拒绝了操作，本地意图已保留"),
                SyncActionOutcome.Cancelled => new CommandResult(CommandOutcome.Unknown, "操作结果确认中，不会重复提交"),
                SyncActionOutcome.Offline => new CommandResult(CommandOutcome.Queued, Describe(task, queue)),
                SyncActionOutcome.StorageError => new CommandResult(CommandOutcome.Protocol, "本地存储暂不可用，操作仍保留"),
                _ => new CommandResult(CommandOutcome.Unknown, "操作结果确认中"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var queue = await projection.GetQueueAsync(taskId, CancellationToken.None).ConfigureAwait(false);
            return queue?.State is "in_flight" or "unknown"
                ? new CommandResult(CommandOutcome.Unknown, "操作结果确认中，不会重复提交")
                : new CommandResult(CommandOutcome.Queued, "操作已保存，待同步");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Describe(SyncedTask? task, CommandQueueView? queue)
    {
        if (queue?.State is "unknown" or "in_flight")
        {
            return task is { IsCompleted: true, IsArchived: true } ? "完成并归档，结果确认中" : "操作结果确认中";
        }

        if (task is { IsCompleted: true, IsArchived: true })
        {
            return "完成并归档，待同步";
        }

        if (task?.IsArchived == true)
        {
            return "归档待同步";
        }

        return queue?.LastErrorCode == "sync.process_recovered" ? "操作结果确认中" : "已保存，待同步";
    }
}
