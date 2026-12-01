using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Util;
using Android.Widget;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Provides the native Launcher list for tasks and for scrollable task details.</summary>
[Service(Exported = true, Permission = "android.permission.BIND_REMOTEVIEWS")]
public sealed class TaskWidgetService : RemoteViewsService
{
    public override IRemoteViewsFactory OnGetViewFactory(Intent? intent)
    {
        var id = intent?.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId)
            ?? AppWidgetManager.InvalidAppwidgetId;
        var owner = intent?.GetStringExtra(WidgetActionReceiver.ExtraOwner);
        Guid? detailId = Guid.TryParse(intent?.GetStringExtra(WidgetActionReceiver.ExtraTaskId), out var taskId) ? taskId : null;
        return new TaskRowFactory(ApplicationContext ?? this, id, owner, detailId,
            intent?.GetIntExtra(WidgetViewport.RowHeightExtra, 0) ?? 0);
    }
}

internal sealed class TaskRowFactory(Context context, int widgetId, string? owner, Guid? detailId, int rowHeightPx)
    : Java.Lang.Object, RemoteViewsService.IRemoteViewsFactory
{
    private IReadOnlyList<CardTaskRow> _rows = [];
    private (string Title, string Notes)? _detail;

    public int Count => detailId is not null || _rows.Count == 0 ? 1 : _rows.Count;
    public bool HasStableIds => true;
    public RemoteViews? LoadingView => null;
    public int ViewTypeCount => 3;

    public void OnCreate() { }
    public void OnDestroy() { }

    public void OnDataSetChanged()
    {
        if (string.IsNullOrEmpty(owner)) return;

        if (detailId is { } taskId)
        {
            _detail = MobileServices.Kernel.ReadWidgetDetailAsync(taskId, owner, CancellationToken.None).GetAwaiter().GetResult();
            return;
        }

        _rows = MobileServices.Kernel.ReadWidgetRowsAsync(owner, WidgetPageStore.IsArchived(context, widgetId), CancellationToken.None).GetAwaiter().GetResult();
        WidgetDiagnostics.LogOptions(context, widgetId);
    }

    public RemoteViews? GetViewAt(int position)
    {
        if (detailId is not null)
        {
            var detail = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail_row);
            detail.SetTextViewText(Resource.Id.widget_detail_title, _detail?.Title ?? context.GetString(Resource.String.widget_detail_unavailable));
            detail.SetTextViewText(Resource.Id.widget_detail_notes, _detail?.Notes ?? string.Empty);
            return detail;
        }

        var rows = _rows;
        if (rows.Count == 0)
        {
            var empty = new RemoteViews(context.PackageName, Resource.Layout.widget_task_empty);
            empty.SetTextViewText(Resource.Id.widget_empty_text, context.GetString(WidgetPageStore.IsArchived(context, widgetId)
                ? Resource.String.widget_archived_empty : Resource.String.widget_empty));
            ConfigureHeight(empty, Resource.Id.widget_empty_text);
            return empty;
        }

        if (position < 0 || position >= rows.Count) return null;

        var row = rows[position];
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_task_row);
        views.SetTextViewText(Resource.Id.widget_row_title, row.Title);
        ConfigureHeight(views, Resource.Id.widget_row_frame);
        views.SetImageViewResource(Resource.Id.widget_row_circle,
            row.IsCompleted ? Resource.Drawable.widget_circle_checked : Resource.Drawable.widget_circle_outline);
        views.SetContentDescription(Resource.Id.widget_row_circle, context.GetString(row.IsCompleted
            ? Resource.String.widget_task_completed_toggle : Resource.String.widget_task_pending_toggle));

        var body = RowAction(row.Id, WidgetActionReceiver.DetailAction);
        // Some launchers dispatch collection clicks to the row root.
        views.SetOnClickFillInIntent(Resource.Id.widget_row_circle, CircleAction(row.Id, row.IsCompleted, widgetId));
        views.SetOnClickFillInIntent(Resource.Id.widget_row_root, body);
        views.SetOnClickFillInIntent(Resource.Id.widget_row_title, body);
        return views;
    }

    public long GetItemId(int position)
    {
        var rows = _rows;
        if (position < 0 || position >= rows.Count) return 0;

        Span<byte> bytes = stackalloc byte[16];
        rows[position].Id.TryWriteBytes(bytes);
        return BitConverter.ToInt64(bytes[..8]) ^ BitConverter.ToInt64(bytes[8..]);
    }

    private static long CircleGeneration(int widgetId) =>
        (long)SystemClock.UptimeMillis() * 1024L + (uint)widgetId;

    private static Intent CircleAction(Guid id, bool completed, int widgetId)
    {
        var intent = RowAction(id, CardActionCodec.ToggleCompleteWire);
        intent.PutExtra(WidgetActionReceiver.ExtraDesiredCompletion, !completed);
        intent.PutExtra(WidgetActionReceiver.ExtraIntentGeneration, CircleGeneration(widgetId));
        return intent;
    }

    private static Intent RowAction(Guid id, string action)
    {
        var intent = new Intent();
        intent.PutExtra(WidgetActionReceiver.ExtraTaskId, id.ToString("D"));
        intent.PutExtra(WidgetActionReceiver.ExtraAction, action);
        return intent;
    }

    private void ConfigureHeight(RemoteViews views, int id)
    {
        if (rowHeightPx > 0 && OperatingSystem.IsAndroidVersionAtLeast(31))
            views.SetViewLayoutHeight(id, rowHeightPx, (int)ComplexUnitType.Px);
    }
}
