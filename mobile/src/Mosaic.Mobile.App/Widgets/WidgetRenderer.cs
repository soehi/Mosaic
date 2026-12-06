using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Util;
using Android.Views;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.Core;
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
            var pairing = PairingText(context, model);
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
        (string Headline, string Detail, bool InProgress, bool OffersRetry)? pairing)
    {
        var views = new RemoteViews(context.PackageName, viewport.Rows == 2 ? Resource.Layout.widget_tasks_tall : Resource.Layout.widget_tasks);
        var signedOut = IsSignedOut(model);
        var showList = pairing is null && model.OwnerKey is not null
            && model.State is CardState.Empty or CardState.Ready;
        var expired = model.State == CardState.SessionExpired;
        var headline = pairing?.Headline ?? (signedOut
            ? context.GetString(expired ? Resource.String.widget_session_expired : Resource.String.widget_signed_out)
            : model.Headline);
        var detail = pairing?.Detail ?? (signedOut
            ? context.GetString(expired ? Resource.String.widget_session_expired_hint : Resource.String.widget_scan_hint)
            : model.Detail);
        views.SetViewVisibility(Resource.Id.widget_list, showList ? ViewStates.Visible : ViewStates.Gone);
        views.SetViewVisibility(Resource.Id.widget_auth, showList ? ViewStates.Gone : ViewStates.Visible);
        views.SetViewVisibility(Resource.Id.widget_top_controls, showList ? ViewStates.Visible : ViewStates.Gone);
        views.SetTextViewText(Resource.Id.widget_auth_text, headline);
        views.SetTextViewText(Resource.Id.widget_auth_detail, detail);
        // A sync/save failure must stay visible on the list itself: show the model
        // detail in the status line only when it carries a failure, so a normal
        // Ready/Empty list keeps the exact same layout (the line stays gone).
        var failureDetail = showList && IsFailureDetail(model);
        views.SetTextViewText(Resource.Id.widget_detail_status, model.Detail);
        views.SetViewVisibility(Resource.Id.widget_detail_status, failureDetail ? ViewStates.Visible : ViewStates.Gone);
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            views.SetViewLayoutHeight(Resource.Id.widget_list, viewport.Rows * viewport.RowHeightPx, (int)ComplexUnitType.Px);
        }
        if (showList && model.OwnerKey is { } owner)
        {
            BindRightControls(context, views, appWidgetId);
            BindAdapter(context, views, appWidgetId, owner, viewport.RowHeightPx, detailId: null);
            views.SetPendingIntentTemplate(Resource.Id.widget_list, TaskTemplate(context, appWidgetId, owner));
        }
        views.SetViewVisibility(Resource.Id.widget_scan_button, pairing?.OffersRetry == false ? ViewStates.Gone : ViewStates.Visible);
        views.SetOnClickPendingIntent(Resource.Id.widget_scan_button, ScanPendingIntent(context, appWidgetId));
        BindServerStatus(context, views, model);
        return views;
    }

    /// <summary>True when the model carries a sync or save failure that stays on the list row.</summary>
    private static bool IsFailureDetail(CardModel model) =>
        string.Equals(model.Detail, MobileKernel.SyncFailureDetail, StringComparison.Ordinal)
        || string.Equals(model.Detail, MobileKernel.SaveFailureDetail, StringComparison.Ordinal);

    private static RemoteViews BuildDetailViews(Context context, int appWidgetId, string owner, Guid taskId, CardModel model)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail);
        BindAdapter(context, views, appWidgetId, owner, rowHeightPx: 0, taskId);
        BindServerStatus(context, views, model);
        // Attachment rows carry a fill-in intent; without a template on the detail
        // list the launcher has nothing to merge those extras into.
        views.SetPendingIntentTemplate(Resource.Id.widget_list, TaskTemplate(context, appWidgetId, owner));
        views.SetOnClickPendingIntent(Resource.Id.widget_detail_collapse,
            ControlPendingIntent(context, appWidgetId, WidgetActionReceiver.ActionCollapse, "collapse", 0x4D4F3300));
        return views;
    }

    private static void BindRightControls(Context context, RemoteViews views, int id)
    {
        var refreshing = WidgetRefreshWorker.IsRefreshing;
        views.SetImageViewResource(Resource.Id.widget_refresh_button, refreshing ? 0 : Resource.Drawable.widget_refresh_icon);
        views.SetViewVisibility(Resource.Id.widget_refresh_animation, refreshing ? ViewStates.Visible : ViewStates.Gone);
        views.SetContentDescription(Resource.Id.widget_refresh_button, context.GetString(refreshing
            ? Resource.String.widget_refreshing : Resource.String.widget_refresh));
        views.SetOnClickPendingIntent(Resource.Id.widget_refresh_button, RefreshPendingIntent(context, id));
        var showingArchived = WidgetPageStore.IsArchived(context, id);
        views.SetImageViewResource(Resource.Id.widget_archive_page_button,
            showingArchived ? Resource.Drawable.widget_unarchive_icon : Resource.Drawable.widget_archive_inactive_icon);
        views.SetContentDescription(Resource.Id.widget_archive_page_button, context.GetString(showingArchived
            ? Resource.String.widget_show_unarchived : Resource.String.widget_show_archived));
        views.SetOnClickPendingIntent(Resource.Id.widget_archive_page_button, ArchivePagePendingIntent(context, id));
    }

    private static void BindServerStatus(Context context, RemoteViews views, CardModel model)
    {
        var serverReachable = model.ServerReachable ?? WidgetServerStatusStore.Read(context);
        views.SetImageViewResource(Resource.Id.widget_server_status, serverReachable switch
        {
            true => Resource.Drawable.widget_status_bar_connected,
            false => Resource.Drawable.widget_status_bar_disconnected,
            _ => Resource.Drawable.widget_status_bar_unknown,
        });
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
        // The list factory reads the current archive page in OnDataSetChanged.
        // Keep its identity across page changes so the host invalidates the same cache.
        var key = $"{rowHeightPx}/{detailId?.ToString("N") ?? "list"}/{owner.GetHashCode():X8}";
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

    /// <summary>Asks one instance to rebuild its list rows, e.g. after a download status change.</summary>
    public static void NotifyRowsChanged(Context context, int appWidgetId)
    {
        var manager = AppWidgetManager.GetInstance(context);
        if (manager is null || appWidgetId < 0)
        {
            return;
        }

#pragma warning disable CA1422
        manager.NotifyAppWidgetViewDataChanged(appWidgetId, Resource.Id.widget_list);
#pragma warning restore CA1422
    }

    private static bool IsSignedOut(CardModel model) =>
        model.State is CardState.NeedsConfiguration or CardState.NeedsSignIn or CardState.SessionExpired;

    private static (string Headline, string Detail, bool InProgress, bool OffersRetry)? PairingText(Context context, CardModel model)
    {
        var pending = PendingPairingStore.Presentation(context);
        var notice = WidgetPairingPresentation.Select(
            IsSignedOut(model), pending.Code, pending.IsPairing, pending.Error, pending.ErrorAt, DateTimeOffset.UtcNow);
        if (notice is null) return null;

        // A signed-in failure keeps the account headline so the notice adds
        // recovery information instead of replacing what the account shows.
        return (notice.Headline ?? model.Headline, notice.Detail, notice.InProgress, notice.OffersRetry);
    }

    private static void RenderSafe(Context context, AppWidgetManager manager, int appWidgetId, CardModel model)
    {
        try
        {
            var pairing = PairingText(context, model);
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_tasks_safe);
            views.SetTextViewText(Resource.Id.safe_headline, pairing?.Headline ?? model.Headline);
            views.SetTextViewText(Resource.Id.safe_detail, pairing?.Detail ?? model.Detail);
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
