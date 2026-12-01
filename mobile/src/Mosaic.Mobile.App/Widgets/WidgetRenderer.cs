using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Util;
using Android.Views;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Renders the task list, its expanded detail, or the current sign-in state.</summary>
internal static class WidgetRenderer
{
    public static void Render(Context context, AppWidgetManager manager, int appWidgetId, CardModel model, Guid? detailId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(model);

        try
        {
            Log.Info(WidgetDiagnostics.Tag, "Render start for id=" + appWidgetId);
            var pairing = PairingText(context, IsSignedOut(model));
            var views = detailId is { } taskId && model.OwnerKey is { } owner && pairing is null && model.State == CardState.Ready
                ? BuildDetailViews(context, appWidgetId, owner, taskId, model)
                : WidgetViewport.ForHost(context, manager, appWidgetId,
                    viewport => BuildViews(context, appWidgetId, viewport, model, pairing));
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

    private static RemoteViews BuildViews(Context context, int appWidgetId, WidgetViewport viewport, CardModel model,
        (string Headline, string Detail, bool InProgress)? pairing)
    {
        var views = new RemoteViews(context.PackageName, viewport.Rows == 2 ? Resource.Layout.widget_tasks_tall : Resource.Layout.widget_tasks);
        var signedOut = IsSignedOut(model);
        var showingArchived = WidgetPageStore.IsArchived(context, appWidgetId);
        var rightControls = new RemoteViews(context.PackageName, Resource.Layout.widget_refresh_control);
        var showList = pairing is null && model.OwnerKey is not null && !signedOut
            && (model.State == CardState.Empty || model.State == CardState.Ready && (showingArchived || model.Rows.Count > 0));
        var expired = model.State == CardState.SessionExpired;
        var refreshing = WidgetRefreshWorker.IsRefreshing;
        BindRightControls(context, rightControls, appWidgetId, model, refreshing);
        views.AddView(Resource.Id.widget_right_controls_slot, rightControls);
        var headline = refreshing && pairing is null ? string.Empty : pairing?.Headline ?? (signedOut
            ? context.GetString(expired ? Resource.String.widget_session_expired : Resource.String.widget_signed_out)
            : model.Headline);
        var detail = refreshing && pairing is null ? string.Empty : pairing?.Detail ?? (signedOut
            ? context.GetString(expired ? Resource.String.widget_session_expired_hint : Resource.String.widget_scan_hint)
            : model.Detail);
        views.SetViewVisibility(Resource.Id.widget_list, showList ? ViewStates.Visible : ViewStates.Gone);
        views.SetViewVisibility(Resource.Id.widget_auth, showList ? ViewStates.Gone : ViewStates.Visible);
        var showPrimaryAction = showList && !showingArchived && model.Rows.Count > 0;
        views.SetViewVisibility(Resource.Id.widget_primary_action_label, showPrimaryAction ? ViewStates.Visible : ViewStates.Gone);
        if (showPrimaryAction) views.SetTextViewText(Resource.Id.widget_primary_action_label, context.GetString(Resource.String.widget_primary_action_label));
        views.SetTextViewText(Resource.Id.widget_auth_text, headline);
        views.SetTextViewText(Resource.Id.widget_auth_detail, detail);
        if (showingArchived && model.OwnerKey is not null && model.Rows.Count == 0)
        {
            views.SetViewVisibility(Resource.Id.widget_list, ViewStates.Visible);
            views.SetViewVisibility(Resource.Id.widget_auth, ViewStates.Gone);
        }
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            views.SetViewLayoutHeight(Resource.Id.widget_list, viewport.Rows * viewport.RowHeightPx, (int)ComplexUnitType.Px);
        }
        if (showList && model.OwnerKey is { } owner)
        {
            BindAdapter(context, views, appWidgetId, owner, viewport.RowHeightPx, detailId: null);
            views.SetPendingIntentTemplate(Resource.Id.widget_list, TaskTemplate(context, appWidgetId, owner));
        }
        views.SetOnClickPendingIntent(Resource.Id.widget_scan_button, ScanPendingIntent(context, appWidgetId));
        BindServerStatus(context, views, model);
        return views;
    }

    private static RemoteViews BuildDetailViews(Context context, int appWidgetId, string owner, Guid taskId, CardModel model)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail);
        BindAdapter(context, views, appWidgetId, owner, rowHeightPx: 0, taskId);
        BindServerStatus(context, views, model);
        var showDetailAction = !WidgetPageStore.IsArchived(context, appWidgetId) && model.Rows.Count > 0;
        views.SetViewVisibility(Resource.Id.widget_primary_action_label, showDetailAction ? ViewStates.Visible : ViewStates.Gone);
        if (showDetailAction) views.SetTextViewText(Resource.Id.widget_primary_action_label, context.GetString(Resource.String.widget_primary_action_label));
        views.SetTextViewText(Resource.Id.widget_detail_title, model.Rows.FirstOrDefault(row => row.Id == taskId)?.Title ?? string.Empty);
        var detailControls = new RemoteViews(context.PackageName, Resource.Layout.widget_refresh_control);
        BindRightControls(context, detailControls, appWidgetId, model, WidgetRefreshWorker.IsRefreshing);
        views.AddView(Resource.Id.widget_right_controls_slot, detailControls);
        views.SetOnClickPendingIntent(Resource.Id.widget_detail_collapse,
            ControlPendingIntent(context, appWidgetId, WidgetActionReceiver.ActionCollapse, "collapse", 0x4D4F3300));
        return views;
    }

    private static void BindRightControls(Context context, RemoteViews views, int id, CardModel model, bool refreshing)
    {
        views.SetViewVisibility(Resource.Id.widget_refresh_button, refreshing ? ViewStates.Gone : ViewStates.Visible);
        views.SetViewVisibility(Resource.Id.widget_refresh_progress, refreshing ? ViewStates.Visible : ViewStates.Gone);
        views.SetOnClickPendingIntent(Resource.Id.widget_refresh_button, RefreshPendingIntent(context, id));
        var showingArchived = WidgetPageStore.IsArchived(context, id);
        var signedOut = IsSignedOut(model);
        views.SetViewVisibility(Resource.Id.widget_archive_page_button,
            model.OwnerKey is not null && !signedOut ? ViewStates.Visible : ViewStates.Gone);
        views.SetImageViewResource(Resource.Id.widget_archive_page_button,
            showingArchived ? Resource.Drawable.widget_unarchive_icon : Resource.Drawable.widget_archive_inactive_icon);
        views.SetContentDescription(Resource.Id.widget_archive_page_button, context.GetString(showingArchived
            ? Resource.String.widget_show_unarchived : Resource.String.widget_show_archived));
        views.SetOnClickPendingIntent(Resource.Id.widget_archive_page_button, ArchivePagePendingIntent(context, id));
    }

    private static void BindServerStatus(Context context, RemoteViews views, CardModel model)
    {
        var serverReachable = model.ServerReachable ?? WidgetServerStatusStore.Read(context);
        views.SetImageViewResource(Resource.Id.widget_server_status,
            serverReachable == true ? Resource.Drawable.widget_network_connected : Resource.Drawable.widget_network_disconnected);
        views.SetContentDescription(Resource.Id.widget_server_status, context.GetString(serverReachable switch
        {
            true => Resource.String.widget_server_status_connected,
            false => Resource.String.widget_server_status_disconnected,
            _ => Resource.String.widget_server_status_unknown,
        }));
    }

    private static void BindAdapter(Context context, RemoteViews views, int id, string owner, int rowHeightPx, Guid? detailId)
    {
        var adapter = new Intent(context, typeof(TaskWidgetService));
        adapter.PutExtra(AppWidgetManager.ExtraAppwidgetId, id);
        adapter.PutExtra(WidgetViewport.RowHeightExtra, rowHeightPx);
        adapter.PutExtra(WidgetActionReceiver.ExtraOwner, owner);
        if (detailId is { } taskId)
        {
            adapter.PutExtra(WidgetActionReceiver.ExtraTaskId, taskId.ToString("D"));
        }
        // The owner can contain separators that a URI would reject; keep it in
        // the extras and use only a stable-per-process hash for adapter identity.
        var archivePage = WidgetPageStore.IsArchived(context, id);
        var key = $"{rowHeightPx}/{detailId?.ToString("N") ?? (archivePage ? "archived" : "list")}/{owner.GetHashCode():X8}";
        adapter.SetData(Android.Net.Uri.Parse($"mosaic-widget://rows/{id}/{key}"));
#pragma warning disable CA1422
        views.SetRemoteAdapter(Resource.Id.widget_list, adapter);
#pragma warning restore CA1422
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

    private static bool IsSignedOut(CardModel model) =>
        model.State is CardState.NeedsConfiguration or CardState.NeedsSignIn or CardState.SessionExpired;

    private static (string Headline, string Detail, bool InProgress)? PairingText(Context context, bool signedOut)
    {
        var pairing = PendingPairingStore.Presentation(context);
        if (pairing.Code is { } code) return ("配对码 " + code, "在电脑上输入这 6 位数字并批准", true);
        if (pairing.IsPairing) return ("正在获取配对码…", "请保持电脑端配对窗口打开", true);
        if (signedOut && pairing.Error is { } error) return ("配对未完成", error, false);
        return null;
    }

    private static void RenderSafe(Context context, AppWidgetManager manager, int appWidgetId, CardModel model)
    {
        try
        {
            var pairing = PairingText(context, IsSignedOut(model));
            var refreshing = WidgetRefreshWorker.IsRefreshing;
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_tasks_safe);
            views.SetTextViewText(Resource.Id.safe_headline, refreshing ? string.Empty : pairing?.Headline ?? model.Headline);
            views.SetTextViewText(Resource.Id.safe_detail, refreshing && pairing is null ? string.Empty : pairing?.Detail ?? model.Detail);
            manager.UpdateAppWidget(appWidgetId, views);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception or InvalidOperationException or ArgumentException)
        {
            // Nothing else can be rendered; the launcher keeps the previous frame.
        }
    }

    /// <summary>The row supplies the task ID and action. The template binds both to the rendered account.</summary>
    private static PendingIntent TaskTemplate(Context context, int appWidgetId, string owner)
    {
        var intent = new Intent(context, typeof(WidgetActionReceiver));
        intent.SetAction(WidgetActionReceiver.ActionTask);
        intent.SetData(Android.Net.Uri.Parse($"mosaic-widget://task/{appWidgetId}/{owner}"));
        intent.PutExtra(WidgetActionReceiver.ExtraWidgetId, appWidgetId);
        intent.PutExtra(WidgetActionReceiver.ExtraOwner, owner);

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

    private static PendingIntent RefreshPendingIntent(Context context, int appWidgetId) =>
        ControlPendingIntent(context, appWidgetId, WidgetActionReceiver.ActionRefresh, "refresh", 0x4D4F3200);

    private static PendingIntent ArchivePagePendingIntent(Context context, int appWidgetId) =>
        ControlPendingIntent(context, appWidgetId, WidgetActionReceiver.ActionToggleArchived, "archive-page", 0x4D4F3400);

    private static PendingIntent ControlPendingIntent(Context context, int appWidgetId, string action, string path, int requestCode)
    {
        var intent = new Intent(context, typeof(WidgetActionReceiver));
        intent.SetAction(action);
        intent.SetData(Android.Net.Uri.Parse($"mosaic-widget://{path}/{appWidgetId}"));
        intent.PutExtra(WidgetActionReceiver.ExtraWidgetId, appWidgetId);
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            flags |= PendingIntentFlags.Immutable;
        }
        return PendingIntent.GetBroadcast(context, requestCode + (appWidgetId & 0x0FFF), intent, flags)
            ?? throw new InvalidOperationException("Refresh PendingIntent creation failed.");
    }
}
