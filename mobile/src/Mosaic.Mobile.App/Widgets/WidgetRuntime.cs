using Android.Appwidget;
using Android.Content;
using Android.Widget;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// Renders widget instances from the local projection and applies server reachability updates.
/// </summary>
internal static class WidgetRuntime
{
    private static readonly TimeSpan WorkBudget = TimeSpan.FromSeconds(8);
    private static readonly SemaphoreSlim Operations = new(1, 1);

    private static readonly object RenderGate = new();
    private static CardModel? _lastModel;
    private static readonly Dictionary<int, (string Owner, Guid TaskId)> Expanded = new();
    private static readonly Dictionary<(string? Owner, Guid TaskId), long> TaskRenderVersions = new();

    public static async Task ApplyPairingAsync(Context context, Func<CancellationToken, Task> saveSession, CancellationToken ct)
    {
        await Operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await MobileServices.Kernel.ChangeSessionAsync(saveSession, ct).ConfigureAwait(false);
            lock (RenderGate)
            {
                _lastModel = null;
                Expanded.Clear();
                WidgetServerStatusStore.Reset(context);
            }
            WidgetRenderer.NotifyRowsChanged(context);
        }
        finally
        {
            Operations.Release();
        }
    }

    public static void RenderCurrent(Context context)
    {
        lock (RenderGate)
        {
            if (_lastModel is not null)
            {
                Draw(context, _lastModel);
            }
        }
    }

    public static async Task RenderCachedAsync(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            using var budget = new CancellationTokenSource(WorkBudget);
            await Operations.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                var cached = await MobileServices.Kernel.ReadCachedModelAsync(budget.Token).ConfigureAwait(false);
                RenderAll(context, cached);
                WidgetRenderer.NotifyRowsChanged(context);
            }
            finally
            {
                Operations.Release();
            }
        }
        catch (OperationCanceledException)
        {
            RenderCurrent(context);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RenderCurrent(context);
        }
    }

    public static async Task<CardModel> RefreshAsync(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            using var budget = new CancellationTokenSource(WorkBudget);
            return await MobileServices.Kernel.RefreshAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return WithDetail(string.Empty) with { ServerReachable = false };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var previous = WithDetail(string.Empty);
            return previous with { ServerReachable = false };
        }
    }

    public static async Task<CardActionResult> SaveTaskActionAsync(Context context, Guid taskId, TaskAction action, string? owner,
        bool? desiredCompletion = null, long renderVersion = 0)
    {
        using var budget = new CancellationTokenSource(WorkBudget);
        await Operations.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
            var versionKey = (owner, taskId);
            if (renderVersion > 0 && TaskRenderVersions.TryGetValue(versionKey, out var newest) && newest > renderVersion)
            {
                return new CardActionResult(CommandOutcome.AlreadyApplied, "已有更新的任务操作", _lastModel ?? MobileServices.Syncing());
            }
            if (renderVersion > 0) TaskRenderVersions[versionKey] = renderVersion;
            else TaskRenderVersions[versionKey] = TaskRenderVersions.GetValueOrDefault(versionKey) + 1;
            var result = await MobileServices.Kernel.SaveTaskIntentAsync(taskId, action, owner, budget.Token, desiredCompletion).ConfigureAwait(false);
            if (result.IsSuccess && action == TaskAction.Archive)
            {
                lock (RenderGate)
                {
                    foreach (var id in Expanded.Where(entry => entry.Value == (result.Model.OwnerKey, taskId)).Select(entry => entry.Key).ToArray())
                    {
                        Expanded.Remove(id);
                    }
                }
            }
            RenderAll(context, result.Model);
            WidgetRenderer.NotifyRowsChanged(context);
            return result;
        }
        finally
        {
            Operations.Release();
        }
    }

    public static void RenderAll(Context context, CardModel model)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(model);

        lock (RenderGate)
        {
            WidgetServerStatusStore.Remember(context, model);
            if (_lastModel is not null && _lastModel.OwnerKey != model.OwnerKey)
            {
                Expanded.Clear();
            }
            if (_lastModel is null || _lastModel.OwnerKey != model.OwnerKey || _lastModel.RenderVersion <= model.RenderVersion)
            {
                _lastModel = model;
            }
            Draw(context, _lastModel);
        }
    }

    private static void Draw(Context context, CardModel model)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null) return;

        foreach (var id in InstanceIds(context, manager))
        {
            RenderInstance(context, manager, id, model);
        }
    }

    private static void RenderInstance(Context context, AppWidgetManager manager, int id, CardModel model)
    {
        Guid? detailId = Expanded.TryGetValue(id, out var detail) && detail.Owner == model.OwnerKey
            ? detail.TaskId : null;
        WidgetRenderer.Render(context, manager, id, model, detailId);
    }

    public static async Task ExpandTaskAsync(Context context, int id, string owner, Guid taskId)
    {
        using var budget = new CancellationTokenSource(WorkBudget);
        await Operations.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
            var model = await MobileServices.Kernel.ReadCachedModelAsync(budget.Token).ConfigureAwait(false);
            if (model.OwnerKey != owner || await MobileServices.Kernel.ReadWidgetDetailAsync(taskId, owner, budget.Token).ConfigureAwait(false) is null)
            {
                return;
            }

            var manager = AppWidgetManager.GetInstance(context);
            if (manager is null || !InstanceIds(context, manager).Contains(id)) return;

            lock (RenderGate)
            {
                if (_lastModel is not null && _lastModel.OwnerKey != owner) return;
                Expanded[id] = (owner, taskId);
                RenderInstance(context, manager, id, _lastModel ?? model);
            }
        }
        finally
        {
            Operations.Release();
        }
    }

    public static void ToggleArchived(Context context, int id)
    {
        _ = WidgetPageStore.ToggleArchived(context, id);
        ForgetWidget(id);
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null || !InstanceIds(context, manager).Contains(id)) return;

        CardModel? current;
        lock (RenderGate)
        {
            current = _lastModel;
            if (current is not null)
            {
                WidgetRenderer.Render(context, manager, id, current, detailId: null);
            }
        }
        if (current is null) _ = RenderCachedAsync(context);
        WidgetRenderer.NotifyRowsChanged(context);
    }

    public static void CollapseTask(Context context, int id)
    {
        ForgetWidget(id);
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null || !InstanceIds(context, manager).Contains(id)) return;

        lock (RenderGate)
        {
            if (_lastModel is not null)
            {
                RenderInstance(context, manager, id, _lastModel);
                return;
            }
        }
        _ = RenderCachedAsync(context);
    }

    public static void ForgetWidget(int id)
    {
        lock (RenderGate)
        {
            Expanded.Remove(id);
        }
    }

    public static int[] InstanceIds(Context context, AppWidgetManager manager)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(manager);

        var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(TaskWidgetProvider))!);
        return manager.GetAppWidgetIds(provider) ?? [];
    }

    public static void ShowToast(Context context, string message)
    {
        try
        {
            Toast.MakeText(context, message, ToastLength.Short)?.Show();
        }
        catch (Exception exception) when (exception is Java.Lang.Exception)
        {
            // A missing toast never breaks the widget update.
        }
    }

    /// <summary>Keeps the last task rows visible when a background round trip fails.</summary>
    private static CardModel WithDetail(string detail)
    {
        lock (RenderGate)
        {
            return _lastModel is null
                ? MobileServices.Fallback(detail)
                : _lastModel with { Detail = detail };
        }
    }
}
