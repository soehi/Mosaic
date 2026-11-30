using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Util;
using Android.Views;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// Binds a <see cref="CardModel"/> to the widget. The visible surface is a
/// single <see cref="Android.Widget.ListView"/> fed by
/// <see cref="TaskWidgetService"/>: rows come from the list factory, so the
/// widget scrolls natively. Rows are read-only; a signed-out instance swaps the
/// list for the "未登录" panel and its 扫码绑定 button.
///
/// Rendering is defensive: a launcher that rejects the layout degrades to
/// <c>widget_tasks_safe</c>, which is TextView-only and has no actions.
/// </summary>
internal static class WidgetRenderer
{
    public static void Render(Context context, AppWidgetManager manager, int appWidgetId, CardModel model)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(model);

        try
        {
            Log.Info(WidgetDiagnostics.Tag, "Render start for id=" + appWidgetId);
            var views = WidgetViewport.ForHost(context, manager, appWidgetId,
                viewport => BuildViews(context, appWidgetId, viewport, model));
#pragma warning disable CA1422
            manager.UpdateAppWidget(appWidgetId, views);
            manager.NotifyAppWidgetViewDataChanged(appWidgetId, Resource.Id.widget_list);
#pragma warning restore CA1422
            Log.Info(WidgetDiagnostics.Tag, "Render done for id=" + appWidgetId);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException or ArgumentException)
        {
            Log.Warn(WidgetDiagnostics.Tag, "Render failed, falling back: " + exception.Message);
            RenderSafe(context, manager, appWidgetId, model);
        }
    }

    private static RemoteViews BuildViews(Context context, int appWidgetId, WidgetViewport viewport, CardModel model)
    {
        var views = new RemoteViews(context.PackageName, viewport.Rows == 2 ? Resource.Layout.widget_tasks_tall : Resource.Layout.widget_tasks);
        var signedOut = model.State is CardState.NeedsConfiguration or CardState.NeedsSignIn or CardState.SessionExpired;
        var showList = model.State == CardState.Ready && model.Rows.Count > 0;
        views.SetViewVisibility(Resource.Id.widget_mark, viewport.ShowMark && showList ? ViewStates.Visible : ViewStates.Gone);
        views.SetViewVisibility(Resource.Id.widget_list, showList ? ViewStates.Visible : ViewStates.Gone);
        views.SetViewVisibility(Resource.Id.widget_auth, showList ? ViewStates.Gone : ViewStates.Visible);
        if (signedOut)
        {
            var pending = PendingPairingStore.LoadCode(context);
            if (pending is { } code)
            {
                views.SetTextViewText(Resource.Id.widget_auth_text, "配对码 " + code.Code);
                views.SetTextViewText(Resource.Id.widget_auth_detail, "在桌面输入这 6 位数字并批准");
            }
            else if (PendingPairingStore.LoadError(context) is { } error)
            {
                views.SetTextViewText(Resource.Id.widget_auth_text, "配对未完成");
                views.SetTextViewText(Resource.Id.widget_auth_detail, error);
            }
            else
            {
                var expired = model.State == CardState.SessionExpired;
                views.SetTextViewText(Resource.Id.widget_auth_text,
                    context.GetString(expired ? Resource.String.widget_session_expired : Resource.String.widget_signed_out));
                views.SetTextViewText(Resource.Id.widget_auth_detail,
                    context.GetString(expired ? Resource.String.widget_session_expired_hint : Resource.String.widget_scan_hint));
            }
        }
        else
        {
            views.SetTextViewText(Resource.Id.widget_auth_text, model.Headline);
            views.SetTextViewText(Resource.Id.widget_auth_detail, model.Detail);
        }
        var pendingCode = signedOut && PendingPairingStore.LoadCode(context) is not null;
        views.SetViewVisibility(Resource.Id.widget_scan_button, signedOut && !pendingCode ? ViewStates.Visible : ViewStates.Gone);

        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            views.SetViewLayoutHeight(Resource.Id.widget_list, viewport.Rows * viewport.RowHeightPx, (int)ComplexUnitType.Px);
        var adapter = new Intent(context, typeof(TaskWidgetService));
        adapter.PutExtra(AppWidgetManager.ExtraAppwidgetId, appWidgetId);
        adapter.PutExtra(WidgetViewport.RowHeightExtra, viewport.RowHeightPx);
        adapter.PutExtra(WidgetViewport.MarkExtra, viewport.ShowMark);
        adapter.SetData(Android.Net.Uri.Parse($"mosaic-widget://rows/{appWidgetId}/{viewport.RowHeightPx}/{viewport.ShowMark}"));
#pragma warning disable CA1422
        views.SetRemoteAdapter(Resource.Id.widget_list, adapter);
        views.SetPendingIntentTemplate(Resource.Id.widget_list, TaskTemplate(context, appWidgetId));
#pragma warning restore CA1422
        views.SetOnClickPendingIntent(Resource.Id.widget_scan_button, ScanPendingIntent(context, appWidgetId));
        views.SetOnClickPendingIntent(Resource.Id.widget_refresh_button, RefreshPendingIntent(context, appWidgetId));
        return views;
    }

    /// <summary>Asks every instance of this provider to rebuild its list rows.</summary>
    public static void NotifyRowsChanged(Context context)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null)
        {
            return;
        }

        var provider = new ComponentName(context, Java.Lang.Class.FromType(typeof(TaskWidgetProvider))!);
        var ids = manager.GetAppWidgetIds(provider);
        if (ids is { Length: > 0 })
        {
#pragma warning disable CA1422
            manager.NotifyAppWidgetViewDataChanged(ids, Resource.Id.widget_list);
#pragma warning restore CA1422
        }
    }

    private static void RenderSafe(Context context, AppWidgetManager manager, int appWidgetId, CardModel model)
    {
        try
        {
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_tasks_safe);
            views.SetTextViewText(Resource.Id.safe_headline, model.Headline);
            views.SetTextViewText(Resource.Id.safe_detail, model.Detail);
            manager.UpdateAppWidget(appWidgetId, views);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException or ArgumentException)
        {
            // Nothing else can be rendered; the launcher keeps the previous frame.
        }
    }

    /// <summary>
    /// One template for every row. The row's fill-in intent supplies only the
    /// task id; the merged intent can reach nothing but the read-only receiver,
    /// which shows the desktop-only prompt instead of enqueueing a command.
    /// </summary>
    private static PendingIntent TaskTemplate(Context context, int appWidgetId)
    {
        var intent = new Intent(context, typeof(WidgetActionReceiver));
        intent.SetAction(WidgetActionReceiver.ActionTask);
        intent.SetData(Android.Net.Uri.Parse("mosaic-widget://readonly/" + appWidgetId));
        intent.PutExtra(WidgetActionReceiver.ExtraAction, CardActionCodec.CompleteWire);
        intent.PutExtra(WidgetActionReceiver.ExtraWidgetId, appWidgetId);

        // A widget list template must be MUTABLE so the launcher can fill in each
        // row's extras; FLAG_IMMUTABLE is only the default from API 31 onward, and
        // on API 26-30 the flag does not exist. The intent is explicit (our
        // component and action) and the receiver is not exported, so the template
        // cannot be used to reach anything else.
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Mutable;
        }

        return PendingIntent.GetBroadcast(context, TaskTemplateRequestCode(appWidgetId), intent, flags)
            ?? throw new InvalidOperationException("PendingIntent creation failed.");
    }

    private static PendingIntent ScanPendingIntent(Context context, int appWidgetId)
    {
        var intent = new Intent(context, typeof(ScanActivity));
        intent.AddFlags(ActivityFlags.NewTask);

        // The scan activity is internal and explicit, so an immutable PendingIntent
        // cannot be hijacked by a launcher-filled extra.
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Immutable;
        }

        return PendingIntent.GetActivity(context, ScanRequestCode(appWidgetId), intent, flags)
            ?? throw new InvalidOperationException("PendingIntent creation failed.");
    }

    private static int TaskTemplateRequestCode(int appWidgetId) => 0x4D4F3000 + (appWidgetId & 0x0FFF);

    private static int ScanRequestCode(int appWidgetId) => 0x4D4F3100 + (appWidgetId & 0x0FFF);

    private static PendingIntent RefreshPendingIntent(Context context, int appWidgetId)
    {
        var intent = new Intent(context, typeof(WidgetActionReceiver));
        intent.SetAction(WidgetActionReceiver.ActionRefresh);
        intent.SetData(Android.Net.Uri.Parse("mosaic-widget://refresh/" + appWidgetId));
        intent.PutExtra(WidgetActionReceiver.ExtraWidgetId, appWidgetId);
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Immutable;
        }
        return PendingIntent.GetBroadcast(context, 0x4D4F3200 + (appWidgetId & 0x0FFF), intent, flags)
            ?? throw new InvalidOperationException("Refresh PendingIntent creation failed.");
    }
}
