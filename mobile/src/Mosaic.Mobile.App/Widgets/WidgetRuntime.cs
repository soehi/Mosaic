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

    public static async Task ApplyPairingAsync(Context context, Func<CancellationToken, Task> saveSession, CancellationToken ct)
    {
        await Operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await MobileServices.Kernel.ChangeSessionAsync(saveSession, ct).ConfigureAwait(false);
            lock (RenderGate)
            {
                _lastModel = null;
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

    public static async Task<CardActionResult> SaveCompletionAsync(Context context, Guid taskId)
    {
        using var budget = new CancellationTokenSource(WorkBudget);
        await Operations.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
            var result = await MobileServices.Kernel.SaveTaskIntentAsync(taskId, TaskAction.Complete, budget.Token).ConfigureAwait(false);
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
            WidgetRenderer.Render(context, manager, id, model);
        }
    }

    /// <summary>Redraws one instance after its group changed.</summary>
    public static void RenderOne(Context context, int appWidgetId)
    {
        ArgumentNullException.ThrowIfNull(context);

        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null)
        {
            return;
        }

        lock (RenderGate)
        {
            WidgetRenderer.Render(context, manager, appWidgetId, _lastModel ?? MobileServices.Syncing());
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
