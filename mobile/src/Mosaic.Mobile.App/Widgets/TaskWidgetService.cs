using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;
using Android.Util;
using Android.Views;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Projection;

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
    private IReadOnlyList<AttachmentMetadata> _attachments = [];
    private (string Title, string Notes)? _detail;
    private WidgetDownloadStatus? _status;
    private bool _archived;

    public int Count => detailId is not null
        ? 1 + (_status is null ? 0 : 1) + _attachments.Count
        : _rows.Count == 0 ? 1 : _rows.Count;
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
            _attachments = MobileServices.Kernel.ReadWidgetAttachmentsAsync(taskId, owner, CancellationToken.None).GetAwaiter().GetResult();
            _status = WidgetDownloadStatusStore.Read(context, widgetId, taskId);
            return;
        }

        _archived = WidgetPageStore.IsArchived(context, widgetId);
        _rows = MobileServices.Kernel.ReadWidgetRowsAsync(owner, _archived, CancellationToken.None).GetAwaiter().GetResult();
        WidgetDiagnostics.LogOptions(context, widgetId);
    }

    public RemoteViews? GetViewAt(int position)
    {
        if (detailId is { } taskId)
        {
            if (_status is { } status && position <= 0)
            {
                return StatusRow(status);
            }

            var offset = _status is null ? 0 : 1;
            return position - offset <= 0 ? DetailRow() : AttachmentRow(taskId, position - offset - 1);
        }

        var rows = _rows;
        if (rows.Count == 0)
        {
            var empty = new RemoteViews(context.PackageName, Resource.Layout.widget_task_empty);
            empty.SetTextViewText(Resource.Id.widget_empty_text, context.GetString(_archived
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
        views.SetOnClickFillInIntent(Resource.Id.widget_row_circle, CircleAction(row.Id, row.IsCompleted));
        views.SetViewVisibility(Resource.Id.widget_row_note_indicator,
            row.HasNotes && !_archived ? ViewStates.Visible : ViewStates.Gone);

        var body = RowAction(row.Id, WidgetActionReceiver.DetailAction);
        views.SetOnClickFillInIntent(Resource.Id.widget_row_root, body);
        views.SetOnClickFillInIntent(Resource.Id.widget_row_title, body);
        return views;
    }

    /// <summary>
    /// The latest attachment download state, rendered first so a background worker
    /// can report progress without any notification permission. Reuses the detail
    /// row layout; the row has no click action.
    /// </summary>
    private RemoteViews StatusRow(WidgetDownloadStatus status)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail_row);
        views.SetTextViewText(Resource.Id.widget_detail_title, StatusText(status));
        views.SetTextViewText(Resource.Id.widget_detail_notes, string.Empty);
        return views;
    }

    private string StatusText(WidgetDownloadStatus status) => status.State switch
    {
        WidgetDownloadState.Completed => string.Format(System.Globalization.CultureInfo.CurrentCulture,
            context.GetString(Resource.String.attachment_status_saved), status.FileName ?? status.AttachmentId),
        WidgetDownloadState.Failed => string.Format(System.Globalization.CultureInfo.CurrentCulture,
            context.GetString(Resource.String.attachment_status_failed),
            status.Reason ?? context.GetString(Resource.String.attachment_status_reason_failed)),
        _ => context.GetString(Resource.String.attachment_status_downloading),
    };

    /// <summary>The notes header row that occupies position 0 of the detail, or 1 when a download status row is present.</summary>
    private RemoteViews DetailRow()
    {
        var detail = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail_row);
        detail.SetTextViewText(Resource.Id.widget_detail_title, _detail?.Title ?? context.GetString(Resource.String.widget_detail_unavailable));
        detail.SetTextViewText(Resource.Id.widget_detail_notes, _detail?.Notes ?? string.Empty);
        return detail;
    }

    /// <summary>
    /// One attachment row (file name + size). Reuses the detail row layout so no new
    /// layout is needed; the whole row is a fill-in intent carrying task key and
    /// attachment id, which the receiver turns into a background download.
    /// </summary>
    private RemoteViews? AttachmentRow(Guid taskId, int index)
    {
        if (index < 0 || index >= _attachments.Count) return null;

        var attachment = _attachments[index];
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_task_detail_row);
        views.SetTextViewText(Resource.Id.widget_detail_title, AttachmentDisplay.SafeFileName(attachment.FileName));
        views.SetTextViewText(Resource.Id.widget_detail_notes, AttachmentDisplay.FormatSize(attachment.SizeBytes));

        var intent = new Intent();
        intent.PutExtra(WidgetActionReceiver.ExtraAction, AttachmentActionCodec.Action);
        foreach (var extra in AttachmentActionCodec.BuildFillInExtras(taskId, attachment.Id))
        {
            intent.PutExtra(extra.Key, extra.Value);
        }

        views.SetOnClickFillInIntent(Resource.Id.widget_detail_title, intent);
        views.SetOnClickFillInIntent(Resource.Id.widget_detail_notes, intent);
        return views;
    }

    public long GetItemId(int position)
    {
        if (detailId is not null)
        {
            if (_status is not null && position <= 0)
            {
                return 1;
            }

            var offset = _status is null ? 0 : 1;
            var normalized = position - offset;
            return normalized <= 0 || normalized - 1 >= _attachments.Count ? 0 : HashId(_attachments[normalized - 1].Id);
        }

        var rows = _rows;
        if (position < 0 || position >= rows.Count) return 0;
        return HashId(rows[position].Id.ToString("D"));
    }

    private static long HashId(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return BitConverter.ToInt64(bytes[..8]) ^ BitConverter.ToInt64(bytes[8..]);
    }

    private static long HashId(string id)
    {
        if (!Guid.TryParse(id, out var parsed)) return 0;
        return HashId(parsed);
    }

    private static Intent CircleAction(Guid id, bool completed)
    {
        var intent = RowAction(id, CardActionCodec.ToggleCompleteWire);
        intent.PutExtra(WidgetActionReceiver.ExtraDesiredCompletion, !completed);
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
