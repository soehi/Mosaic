using Android.App;
using Android.Appwidget;
using Android.Content;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>System broadcasts only schedule durable rendering/sync and return immediately.</summary>
[BroadcastReceiver(Label = "@string/app_name", Exported = true)]
[IntentFilter(new[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
[MetaData(AppWidgetManager.MetaDataAppwidgetProvider, Resource = "@xml/widget_tasks_info")]
public sealed class TaskWidgetProvider : AppWidgetProvider
{
    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context is null || appWidgetIds is null || appWidgetIds.Length == 0)
        {
            return;
        }

        SyncScheduler.EnqueueNow(context);
        _ = RenderFromCacheAsync(context, GoAsync());
    }

    private static async Task RenderFromCacheAsync(Context context, BroadcastReceiver.PendingResult? pending)
    {
        try
        {
            await Task.Run(() => WidgetRuntime.RenderCachedAsync(context)).ConfigureAwait(false);
        }
        finally
        {
            pending?.Finish();
        }
    }

    public override void OnEnabled(Context? context)
    {
        if (context is not null)
        {
            SyncScheduler.SchedulePeriodic(context);
            SyncScheduler.EnqueueNow(context);
        }
    }

    public override void OnDeleted(Context? context, int[]? appWidgetIds)
    {
        foreach (var id in appWidgetIds ?? [])
        {
            WidgetActionReceiver.ForgetWidget(id);
            WidgetRuntime.ForgetWidget(id);
            if (context is not null)
            {
                WidgetPageStore.Remove(context, id);
                WidgetDownloadStatusStore.Clear(context, id);
            }
        }
    }

    public override void OnDisabled(Context? context)
    {
        if (context is not null)
        {
            SyncScheduler.CancelAll(context);
        }
    }

    public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? appWidgetManager, int appWidgetId, Android.OS.Bundle? newOptions)
    {
        if (context is not null)
        {
            SyncScheduler.EnqueueNow(context);
        }
    }
}
