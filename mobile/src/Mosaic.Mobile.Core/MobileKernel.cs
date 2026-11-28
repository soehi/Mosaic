using System.Globalization;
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
    private readonly string _appDataDirectory;
    private readonly IFluidCloudAdapter _fluidCloud;
    private readonly TaskCommandService _commands;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TaskProjection? _projection;
    private ProjectionIdentity? _identity;
    private SessionRestoreResult? _restore;
    private ServerConfiguration? _configuration;

    public MobileKernel(IServerConfigProvider config, SessionManager session, IMosaicApiFactory apiFactory,
        string appDataDirectory, TimeProvider? time = null, IFluidCloudAdapter? fluidCloud = null)
    {
        _config = config;
        _session = session;
        _apiFactory = apiFactory;
        _appDataDirectory = appDataDirectory;
        _time = time ?? TimeProvider.System;
        _fluidCloud = fluidCloud ?? new UnavailableFluidCloudAdapter();
        _commands = new TaskCommandService(session, _time);
    }

    public FluidCloudStatus FluidCloud => _fluidCloud.Status;

    public async Task<CardModel> EnqueueTaskIntentAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var projection = await EnsureProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                return CardModelBuilder.Status(CardState.Offline, _fluidCloud.Status, "连接尚未就绪，请稍后重试");
            }

            var deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            var queued = await projection.EnqueueIntentAsync(taskId, action, deviceId, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            var model = await BuildAsync(projection, cancellationToken).ConfigureAwait(false);
            return model with { Detail = queued.Message };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CardModel> SynchronizeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var projection = await EnsureProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                var state = _configuration is null ? CardState.NeedsConfiguration
                    : _restore?.State switch
                    {
                        SessionState.SignedOut => CardState.NeedsSignIn,
                        SessionState.Expired => CardState.SessionExpired,
                        SessionState.Unavailable => CardState.Unavailable,
                        _ => CardState.Offline,
                    };
                return CardModelBuilder.Status(state, _fluidCloud.Status, state == CardState.Offline ? "离线：显示当前账号的已保存任务" : null);
            }

            var transport = new MosaicSyncTransport(_apiFactory.Create(_configuration!.BaseUri), _session);
            var coordinator = new SyncCoordinator(transport, _time);
            var result = await coordinator.PushThenPullAsync(projection,
                await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            if (result.Outcome == SyncActionOutcome.SessionExpired)
            {
                return CardModelBuilder.Status(CardState.SessionExpired, _fluidCloud.Status, "会话已失效，请重新配对");
            }
            if (result.Outcome == SyncActionOutcome.CapabilityUnsupported)
            {
                return CardModelBuilder.Status(CardState.Unavailable, _fluidCloud.Status,
                    "服务端不支持同步协议 v2，离线操作已保留；请升级服务端后重试");
            }

            var model = await BuildAsync(projection, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is SyncActionOutcome.Offline or SyncActionOutcome.Unknown)
            {
                model = model with { Detail = "离线操作已保存，等待同步确认" };
            }
            await _fluidCloud.PublishAsync(model, cancellationToken).ConfigureAwait(false);
            return model;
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
            var projection = await EnsureProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                return [];
            }

            await projection.RecoverInFlightAsync(cancellationToken).ConfigureAwait(false);
            return await projection.ListForWidgetAsync(group, limit, cancellationToken).ConfigureAwait(false);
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

        var model = await EnqueueTaskIntentAsync(taskId, taskAction, cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _commands.ExecuteAsync(_apiFactory.Create(_configuration!.BaseUri), _projection!, taskId, taskAction,
                await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            model = await BuildAsync(_projection!, cancellationToken).ConfigureAwait(false);
            return new CardActionResult(result.Outcome, result.Message, model with { Detail = result.Message });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<WidgetTaskItem>> ListWidgetItemsAsync(CancellationToken cancellationToken)
    {
        var tasks = await ReadTasksAsync(WidgetTaskGroup.All, 10_000, cancellationToken).ConfigureAwait(false);
        return tasks.Select(ToWidgetItem).ToList();
    }

    private async Task<CardModel> ReadModelAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _projection is null ? CardModelBuilder.Status(CardState.NeedsConfiguration, _fluidCloud.Status)
                : await BuildAsync(_projection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TaskProjection?> EnsureProjectionAsync(CancellationToken cancellationToken)
    {
        _configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        if (_configuration is null)
        {
            return null;
        }

        _restore = await _session.RestoreAsync(_configuration, cancellationToken).ConfigureAwait(false);
        if (_restore.State != SessionState.SignedIn)
        {
            return null;
        }

        var identity = ProjectionIdentity.Create(_configuration.NormalizedOrigin, _restore.UserId!);
        if (_projection is not null && _identity == identity)
        {
            return _projection;
        }

        if (_projection is not null)
        {
            await _projection.DisposeAsync().ConfigureAwait(false);
            _projection = null;
        }

        var open = await TaskProjection.OpenAsync(identity, _appDataDirectory, cancellationToken).ConfigureAwait(false);
        if (!open.IsOpened)
        {
            return null;
        }

        _identity = identity;
        _projection = open.Projection;
        return _projection;
    }

    private async Task<CardModel> BuildAsync(TaskProjection projection, CancellationToken cancellationToken)
    {
        var display = await projection.ReadDisplayAsync(cancellationToken).ConfigureAwait(false);
        var counts = display.Counts;
        var rows = display.Tasks.Where(task => !task.IsArchived).Take(CardModelBuilder.RowLimit)
            .Select(task => new CardTaskRow(task.Id, ShortenTitle(task.Title), task.IsCompleted)).ToList();
        var fluid = _fluidCloud.Status;
        var model = counts.Visible == 0
            ? CardModelBuilder.Empty(fluid)
            : CardModelBuilder.Ready(counts, rows, fluid);
        return model with
        {
            OwnerKey = projection.OwnerKey,
            RenderVersion = display.RenderVersion,
            AccountName = _restore?.UserId ?? string.Empty,
            ServerName = _configuration?.BaseUri.Host ?? string.Empty,
        };
    }

    private static WidgetTaskItem ToWidgetItem(SyncedTask task) => new(task.Id, task.Title, task.IsCompleted,
        task.ArchivedAtUtc, task.UpdatedAtUtc);

    private static string ShortenTitle(string value) => value.Length <= 120 ? value : value[..120] + "…";
}
