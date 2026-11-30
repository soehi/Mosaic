using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Util;
using Android.Widget;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>
/// Backs the widget list with a native <see cref="ListView"/>. This is the only
/// supported way to give an app widget a real vertical scroll gesture: plain
/// RemoteViews cannot receive touch events, so a custom swipe would have to be
/// faked with clickable areas and would not scroll.
///
/// This service must be exported. The launcher is a different UID and binds to
/// it with <c>RemoteViewsService.SERVICE_INTERFACE</c>; with
/// <c>exported="false"</c> the bind silently fails, the <c>ListView</c> never
/// receives its factory, and the card shows only its background.
/// </summary>
[Service(Exported = true, Permission = "android.permission.BIND_REMOTEVIEWS")]
public sealed class TaskWidgetService : RemoteViewsService
{
    public override IRemoteViewsFactory OnGetViewFactory(Intent? intent)
    {
        var appWidgetId = intent?.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId)
            ?? AppWidgetManager.InvalidAppwidgetId;
        return new TaskRowFactory(ApplicationContext ?? this, appWidgetId,
            intent?.GetIntExtra(WidgetViewport.RowHeightExtra, 0) ?? 0);
    }
}

/// <summary>Builds the rows for this widget's configured group.</summary>
internal sealed class TaskRowFactory : Java.Lang.Object, RemoteViewsService.IRemoteViewsFactory
{
    private readonly Context _context;

    private IReadOnlyList<WidgetRow> _rows = [];

    private WidgetTaskGroup _group = WidgetTaskGroup.Pending;

    private readonly int _rowHeightPx;

    public TaskRowFactory(Context context, int appWidgetId, int rowHeightPx)
    {
        _context = context;
        AppWidgetId = appWidgetId;
        _rowHeightPx = rowHeightPx;
    }

    public int AppWidgetId { get; }

    public int Count => _rows.Count == 0 ? 1 : _rows.Count;

    public bool HasStableIds => true;

    public void OnCreate()
    {
    }

    public void OnDataSetChanged()
    {
        _group = WidgetGroupStore.Get(_context, AppWidgetId);
        _rows = LoadRows(_context, _group);
        WidgetDiagnostics.LogOptions(_context, AppWidgetId);
    }

    public void OnDestroy()
    {
    }

    public RemoteViews? GetViewAt(int position)
    {
        if (_rows.Count == 0)
        {
            var empty = new RemoteViews(_context.PackageName, Resource.Layout.widget_task_empty);
            empty.SetTextViewText(Resource.Id.widget_empty_text, WidgetTaskGroups.EmptyText(_group));
            ConfigureHeight(empty, Resource.Id.widget_empty_text);
            return empty;
        }

        if (position < 0 || position >= _rows.Count)
        {
            return null;
        }

        var row = _rows[position];
        var views = new RemoteViews(_context.PackageName, Resource.Layout.widget_task_row);
        views.SetTextViewText(Resource.Id.widget_row_title, row.Title);
        ConfigureHeight(views, Resource.Id.widget_row_frame);
        views.SetImageViewResource(
            Resource.Id.widget_row_circle,
            row.IsCompleted ? Resource.Drawable.widget_circle_checked : Resource.Drawable.widget_circle_outline);
        views.SetContentDescription(Resource.Id.widget_row_circle, _context.GetString(row.IsCompleted
            ? Resource.String.widget_task_completed_details : Resource.String.widget_task_pending_details));

        // The row body stays read-only, so tapping the title can never complete a
        // task by accident. Only the circle of an open task carries the completion
        // action. The outer frame also receives the read-only fill-in because some
        // launchers dispatch the tap to the collection item root instead of the
        // nested row; without it those devices behave as if nothing was clickable.
        var openIntent = new Intent();
        openIntent.SetAction(WidgetActionReceiver.ActionTask);
        openIntent.PutExtra(WidgetActionReceiver.ExtraTaskId, row.Id);
        openIntent.PutExtra(WidgetActionReceiver.ExtraAction, CardActionCodec.CompleteWire);

        var readOnlyIntent = new Intent(openIntent);
        readOnlyIntent.PutExtra(WidgetActionReceiver.ExtraReadOnly, true);

        views.SetOnClickFillInIntent(Resource.Id.widget_row_circle, row.IsCompleted ? readOnlyIntent : openIntent);
        views.SetOnClickFillInIntent(Resource.Id.widget_row_root, readOnlyIntent);
        views.SetOnClickFillInIntent(Resource.Id.widget_row_frame, readOnlyIntent);
        return views;
    }

    public RemoteViews? LoadingView => null;

    public int ViewTypeCount => 2;

    public long GetItemId(int position) => position;

    private void ConfigureHeight(RemoteViews views, int id)
    {
        if (_rowHeightPx > 0 && OperatingSystem.IsAndroidVersionAtLeast(31))
            views.SetViewLayoutHeight(id, _rowHeightPx, (int)ComplexUnitType.Px);
    }

    private static IReadOnlyList<WidgetRow> LoadRows(Context context, WidgetTaskGroup group)
    {
        return TaskRowReader.LoadAsync(group, CancellationToken.None).GetAwaiter().GetResult()
            .Select(item => new WidgetRow(item.Id.ToString("D"), item.Title, item.IsCompleted, item.IsArchived, item.UpdatedAtUtc))
            .ToList();
    }
}
