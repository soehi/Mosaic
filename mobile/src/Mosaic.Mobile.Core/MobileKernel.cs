using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core;

public sealed record CardActionResult(CommandOutcome Outcome, string Message, CardModel Model, IReadOnlyList<WidgetTaskItem>? WidgetItems = null)
{
    public bool IsSuccess => Outcome is CommandOutcome.Applied or CommandOutcome.Replayed or CommandOutcome.AlreadyApplied or CommandOutcome.Queued;
}
public sealed record WidgetRefreshResult(CardModel Model, IReadOnlyList<WidgetTaskItem>? WidgetItems);

public interface IFluidCloudAdapterFactory
{
    Mosaic.Mobile.Core.Cards.IFluidCloudAdapter Create();
}

/// <summary>Single v2 composition root. There is no local task editor or main Activity.</summary>
public sealed class MobileKernel
{
    private readonly IServerConfigProvider _config;
    private readonly SessionManager _session;
    private readonly IMosaicApiFactory _apiFactory;
    /// <summary>Shown when the row body is tapped; only the circle writes a completion.</summary>
    public const string RowHintMessage = "点左侧圆圈标记完成";

    private readonly string _appDataDirectory;
    private readonly IFluidCloudAdapter _fluidCloud;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private TaskProjection? _projection;
    private TaskProjection? _syncProjection;
    private ProjectionIdentity? _identity;

    public MobileKernel(IServerConfigProvider config, SessionManager session, IMosaicApiFactory apiFactory,
        string appDataDirectory, TimeProvider? time = null, IFluidCloudAdapter? fluidCloud = null)
    {
        _config = config;
        _session = session;
        _apiFactory = apiFactory;
        _appDataDirectory = appDataDirectory;
        _time = time ?? TimeProvider.System;
        _fluidCloud = fluidCloud ?? new UnavailableFluidCloudAdapter();
    }

    public FluidCloudStatus FluidCloud => _fluidCloud.Status;

    public async Task<CardModel> EnqueueTaskIntentAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken) =>
        (await SaveTaskIntentAsync(taskId, action, cancellationToken).ConfigureAwait(false)).Model;

    /// <summary>Commits the task intent and its display state using only local storage.</summary>
    public Task<CardActionResult> SaveTaskIntentAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken) =>
        SaveTaskIntentAsync(taskId, action, expectedOwner: null, cancellationToken);

    public async Task<CardActionResult> SaveTaskIntentAsync(Guid taskId, TaskAction action, string? expectedOwner, CancellationToken cancellationToken,
        bool? desiredCompletion = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configuration, session, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                var missing = StatusWithoutProjection(configuration, session);
                return new CardActionResult(CommandOutcome.NotReady, missing.Detail ?? "未绑定账号", missing);
            }

            if (expectedOwner is not null && projection.OwnerKey != expectedOwner)
            {
                var current = await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
                return new CardActionResult(CommandOutcome.NotFound, "任务不在当前账号投影中", current);
            }

            var deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            var queued = await projection.EnqueueIntentAsync(taskId, action, deviceId, _time.GetUtcNow(), desiredCompletion, cancellationToken)
                .ConfigureAwait(false);
            var model = await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
            return new CardActionResult(queued.Outcome, queued.Message, model with { Detail = queued.Message });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CardModel> SynchronizeAsync(CancellationToken cancellationToken) =>
        (await RunSyncAsync(null, cancellationToken).ConfigureAwait(false)).Model;

    public async Task<(CardModel Model, bool Retry)> SynchronizeInBackgroundAsync(CancellationToken cancellationToken)
    {
        var (model, result, _) = await RunSyncAsync(null, cancellationToken).ConfigureAwait(false);
        return (model, result?.Outcome is SyncActionOutcome.Queued or SyncActionOutcome.Offline
            or SyncActionOutcome.Unknown or SyncActionOutcome.RateLimited);
    }

    public async Task ChangeSessionAsync(Func<CancellationToken, Task> saveSession, CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await saveSession(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<CardModel> ReadCachedModelAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configuration, session, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            return projection is null
                ? StatusWithoutProjection(configuration, session)
                : await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncedTask>> ReadTasksAsync(WidgetTaskGroup group, int limit, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            return projection is null ? [] : await projection.ListForWidgetAsync(group, limit, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<IReadOnlyList<CardTaskRow>> ReadWidgetRowsAsync(string owner, CancellationToken cancellationToken) =>
        ReadWidgetRowsAsync(owner, archived: false, cancellationToken);

    public async Task<IReadOnlyList<CardTaskRow>> ReadWidgetRowsAsync(string owner, bool archived, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            return projection is not null && projection.OwnerKey == owner
                ? await projection.ListWidgetRowsAsync(archived, cancellationToken).ConfigureAwait(false) : [];
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(string Title, string Notes)?> ReadWidgetDetailAsync(Guid taskId, string owner, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            var task = projection is not null && projection.OwnerKey == owner
                ? await projection.FindAsync(taskId, cancellationToken).ConfigureAwait(false) : null;
            if (task is null || task.IsArchived || TaskPayload.ReadNotes(task.PayloadJson) is not { } notes)
            {
                return null;
            }

            return (task.Title, notes);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CardModel> RefreshAsync(CancellationToken cancellationToken) => await SynchronizeAsync(cancellationToken).ConfigureAwait(false);

    public async Task<WidgetRefreshResult> RefreshWidgetAsync(CancellationToken cancellationToken)
    {
        var model = await SynchronizeAsync(cancellationToken).ConfigureAwait(false);
        var items = await ReadTasksAsync(WidgetTaskGroup.All, 10_000, cancellationToken).ConfigureAwait(false);
        return new WidgetRefreshResult(model, items.Select(ToWidgetItem).ToList());
    }

    public async Task<CardActionResult> ExecuteAsync(Guid taskId, CardAction action, CancellationToken cancellationToken)
    {
        if (action == CardAction.Refresh)
        {
            return new CardActionResult(CommandOutcome.Applied, "已刷新", await RefreshAsync(cancellationToken).ConfigureAwait(false));
        }

        if (!CardActionCodec.TryParseTaskAction(action, out var taskAction))
        {
            return new CardActionResult(CommandOutcome.Protocol, "不支持的操作", CardModelBuilder.Status(CardState.Unavailable, _fluidCloud.Status));
        }

        return await ApplyTaskActionAsync(taskId, taskAction, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CardActionResult> ApplyTaskActionAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken)
    {
        var queued = await SaveTaskIntentAsync(taskId, action, cancellationToken).ConfigureAwait(false);
        if (!queued.IsSuccess)
        {
            return queued;
        }

        var (model, result, items) = await RunSyncAsync(queued.Model.OwnerKey, cancellationToken).ConfigureAwait(false);
        var (outcome, message) = result?.Outcome switch
        {
            SyncActionOutcome.Completed => (CommandOutcome.Applied, action == TaskAction.Archive ? "已归档并同步" : "已标记完成并同步"),
            SyncActionOutcome.Queued or SyncActionOutcome.Offline => (CommandOutcome.Queued, "已保存，等待自动同步"),
            SyncActionOutcome.Unknown => (CommandOutcome.Queued, "已保存，正在确认同步结果"),
            SyncActionOutcome.RateLimited => (CommandOutcome.Queued, "已保存，稍后自动重试"),
            SyncActionOutcome.Conflict => (CommandOutcome.Conflict, "任务已在电脑端修改，请刷新后重试"),
            SyncActionOutcome.Cancelled => (CommandOutcome.Queued, "已保存，稍后自动同步"),
            SyncActionOutcome.SessionExpired => (CommandOutcome.SessionExpired, "会话已失效，请重新扫码绑定"),
            SyncActionOutcome.CapabilityUnsupported => (CommandOutcome.CapabilityUnsupported, "服务端不支持同步协议 v2，请升级服务端"),
            _ => (CommandOutcome.ServerError, "同步失败，已保留本地操作"),
        };
        return new CardActionResult(outcome, message, model with { Detail = message }, items);
    }

    private async Task<(CardModel Model, SyncRunResult? Result, IReadOnlyList<WidgetTaskItem>? Items)> RunSyncAsync(
        string? expectedOwner, CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
            var session = configuration is null ? null : await _session.RestoreAsync(configuration, cancellationToken).ConfigureAwait(false);
            TaskProjection? projection;
            string deviceId;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                projection = await OpenProjectionAsync(configuration, session, cancellationToken).ConfigureAwait(false);
                if (projection is null || (expectedOwner is not null && projection.OwnerKey != expectedOwner))
                {
                    var outcome = session?.State == SessionState.Expired ? new SyncRunResult(SyncActionOutcome.SessionExpired, session.ErrorCode) : null;
                    var status = StatusWithoutProjection(configuration, session);
                    return (status with { ServerReachable = session?.Offline == true ? false : null }, outcome, null);
                }

                _syncProjection = projection;
                deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            var transport = new MosaicSyncTransport(_apiFactory.Create(configuration!.BaseUri), _session);
            var coordinator = new SyncCoordinator(transport, _time);
            var result = await coordinator.SynchronizeAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == SyncActionOutcome.SessionExpired)
            {
                return (CardModelBuilder.Status(CardState.SessionExpired, _fluidCloud.Status, "会话已失效，请重新扫码绑定") with { ServerReachable = true }, result, null);
            }
            if (result.Outcome == SyncActionOutcome.CapabilityUnsupported)
            {
                return (CardModelBuilder.Status(CardState.Unavailable, _fluidCloud.Status,
                    "服务端不支持同步协议 v2；请升级服务端后重试") with { ServerReachable = true }, result, null);
            }

            var model = await BuildAsync(projection, configuration, session!, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is SyncActionOutcome.Offline or SyncActionOutcome.Unknown)
            {
                model = model with { Detail = "离线：显示上次同步的数据" };
            }
            model = model with { ServerReachable = result.Outcome switch
            {
                SyncActionOutcome.Completed or SyncActionOutcome.Queued or SyncActionOutcome.Conflict
                    or SyncActionOutcome.RateLimited or SyncActionOutcome.Rejected => true,
                SyncActionOutcome.Offline or SyncActionOutcome.Unknown => false,
                _ => null,
            } };
            await _fluidCloud.PublishAsync(model, cancellationToken).ConfigureAwait(false);
            var items = expectedOwner is null ? null : (await projection.ListForWidgetAsync(WidgetTaskGroup.All, 10_000, cancellationToken)
                .ConfigureAwait(false)).Select(ToWidgetItem).ToList();
            return (model, result, items);
        }
        finally
        {
            try
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (_syncProjection is not null && _syncProjection != _projection)
                    {
                        await _syncProjection.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _syncProjection = null;
                    _gate.Release();
                }
            }
            finally
            {
                _syncGate.Release();
            }
        }
    }

    public async Task<IReadOnlyList<WidgetTaskItem>> ListWidgetItemsAsync(CancellationToken cancellationToken)
    {
        var tasks = await ReadTasksAsync(WidgetTaskGroup.All, 10_000, cancellationToken).ConfigureAwait(false);
        return tasks.Select(ToWidgetItem).ToList();
    }

    private CardModel StatusWithoutProjection(ServerConfiguration? configuration, SessionRestoreResult? session)
    {
        var state = configuration is null ? CardState.NeedsConfiguration
            : session?.State switch
            {
                SessionState.SignedOut => CardState.NeedsSignIn,
                SessionState.Expired => CardState.SessionExpired,
                SessionState.Unavailable => CardState.Unavailable,
                _ => CardState.Offline,
            };
        return CardModelBuilder.Status(state, _fluidCloud.Status,
            state == CardState.Offline ? "离线：显示当前账号的已保存任务" : null);
    }

    private async Task<(ServerConfiguration? Configuration, SessionRestoreResult? Session, TaskProjection? Projection)> OpenCachedProjectionAsync(
        CancellationToken cancellationToken)
    {
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        var session = configuration is null ? null : await _session.ReadLocalAsync(configuration, cancellationToken).ConfigureAwait(false);
        return (configuration, session, await OpenProjectionAsync(configuration, session, cancellationToken).ConfigureAwait(false));
    }

    // The caller holds _gate only for local work. A sync keeps its projection
    // alive while another account opens its own cache.
    private async Task<TaskProjection?> OpenProjectionAsync(ServerConfiguration? configuration,
        SessionRestoreResult? session, CancellationToken cancellationToken)
    {
        if (configuration is null || session?.State != SessionState.SignedIn)
        {
            return null;
        }

        var identity = ProjectionIdentity.Create(configuration.NormalizedOrigin, session.UserId!);
        if (_projection is not null && _identity == identity)
        {
            return _projection;
        }

        if (_projection is not null && _projection != _syncProjection)
        {
            await _projection.DisposeAsync().ConfigureAwait(false);
        }
        _projection = null;

        if (_syncProjection?.OwnerKey == identity.OwnerKey)
        {
            _projection = _syncProjection;
        }
        else
        {
            var open = await TaskProjection.OpenAsync(identity, _appDataDirectory, cancellationToken).ConfigureAwait(false);
            if (!open.IsOpened)
            {
                return null;
            }
            _projection = open.Projection;
        }
        _identity = identity;
        return _projection;
    }

    private async Task<CardModel> BuildAsync(TaskProjection projection, ServerConfiguration configuration,
        SessionRestoreResult session, CancellationToken cancellationToken)
    {
        var display = await projection.ReadDisplayAsync(cancellationToken).ConfigureAwait(false);
        var counts = display.Counts;
        var rows = display.Tasks.Where(task => !task.IsArchived).Take(CardModelBuilder.RowLimit)
                                                .Select(task => new CardTaskRow(task.Id, ShortenTitle(task.Title), task.IsCompleted, TaskPayload.ReadNotes(task.PayloadJson) is not null)).ToList();
        var fluid = _fluidCloud.Status;
        var model = counts.Visible == 0
            ? CardModelBuilder.Empty(fluid)
            : CardModelBuilder.Ready(counts, rows, fluid);
        return model with
        {
            OwnerKey = projection.OwnerKey,
            RenderVersion = display.RenderVersion,
            AccountName = session.UserId ?? string.Empty,
            ServerName = configuration.BaseUri.Host,
        };
    }

    private static WidgetTaskItem ToWidgetItem(SyncedTask task) => new(task.Id, task.Title, task.IsCompleted,
        task.ArchivedAtUtc, task.UpdatedAtUtc);

    private static string ShortenTitle(string value) => value.Length <= 120 ? value : value[..120] + "…";
}
