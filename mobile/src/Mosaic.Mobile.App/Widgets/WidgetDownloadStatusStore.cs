using Android.Content;

namespace Mosaic.Mobile.App.Widgets;

internal enum WidgetDownloadState
{
    Downloading = 0,
    Completed = 1,
    Failed = 2,
}

/// <summary>One attachment download result bound to the widget that started it.</summary>
internal sealed record WidgetDownloadStatus(
    Guid TaskId,
    string AttachmentId,
    WidgetDownloadState State,
    string? FileName,
    string? Reason);

/// <summary>
/// Persists the latest attachment download state per widget instance so the expanded
/// task detail can render it as a row. SharedPreferences is enough: the row only has
/// to survive the worker/service handoff, not process death beyond a re-render.
/// </summary>
internal static class WidgetDownloadStatusStore
{
    private const string PreferencesPrefix = "mosaic_widget_download_status_";
    private const string TaskKey = "task";
    private const string AttachmentKey = "attachment";
    private const string StateKey = "state";
    private const string FileNameKey = "file_name";
    private const string ReasonKey = "reason";

    public static void MarkDownloading(Context context, int widgetId, Guid taskId, string attachmentId) =>
        Write(context, widgetId, new WidgetDownloadStatus(
            taskId, attachmentId, WidgetDownloadState.Downloading, null, null));

    public static void MarkCompleted(Context context, int widgetId, Guid taskId, string attachmentId, string fileName) =>
        Write(context, widgetId, new WidgetDownloadStatus(
            taskId, attachmentId, WidgetDownloadState.Completed, fileName, null));

    public static void MarkFailed(Context context, int widgetId, Guid taskId, string attachmentId, string reason) =>
        Write(context, widgetId, new WidgetDownloadStatus(
            taskId, attachmentId, WidgetDownloadState.Failed, null, reason));

    public static WidgetDownloadStatus? Read(Context context, int widgetId, Guid taskId)
    {
        if (widgetId < 0) return null;

        try
        {
            var preferences = Preferences(context, widgetId);
            if (preferences is null) return null;
            if (!Guid.TryParse(preferences.GetString(TaskKey, null), out var storedTask) || storedTask != taskId)
            {
                return null;
            }

            var attachmentId = preferences.GetString(AttachmentKey, null);
            var state = preferences.GetInt(StateKey, -1);
            if (string.IsNullOrEmpty(attachmentId) || !Enum.IsDefined(typeof(WidgetDownloadState), state))
            {
                return null;
            }

            return new WidgetDownloadStatus(storedTask, attachmentId, (WidgetDownloadState)state,
                preferences.GetString(FileNameKey, null), preferences.GetString(ReasonKey, null));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public static void Clear(Context context, int widgetId)
    {
        if (widgetId < 0) return;

        try
        {
            Preferences(context, widgetId)?.Edit()?.Clear()?.Apply();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A stale status row never blocks the widget.
        }
    }

    private static void Write(Context context, int widgetId, WidgetDownloadStatus status)
    {
        if (widgetId < 0) return;

        try
        {
            var editor = Preferences(context, widgetId)?.Edit();
            if (editor is null) return;

            editor.PutString(TaskKey, status.TaskId.ToString("D"));
            editor.PutString(AttachmentKey, status.AttachmentId);
            editor.PutInt(StateKey, (int)status.State);
            switch (status.State)
            {
                case WidgetDownloadState.Completed:
                    editor.PutString(FileNameKey, status.FileName ?? status.AttachmentId);
                    editor.Remove(ReasonKey);
                    break;
                case WidgetDownloadState.Failed:
                    editor.PutString(ReasonKey, status.Reason ?? string.Empty);
                    editor.Remove(FileNameKey);
                    break;
                default:
                    editor.Remove(FileNameKey);
                    editor.Remove(ReasonKey);
                    break;
            }
            editor.Apply();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Missing status feedback is not worth failing the download over.
        }
    }

    private static ISharedPreferences? Preferences(Context context, int widgetId) =>
        context.GetSharedPreferences(PreferencesPrefix + widgetId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            FileCreationMode.Private);
}