using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using OperationCanceledException = System.OperationCanceledException;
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

    /// <summary>
    /// Best-effort user-visible prompt. Widget workers run off the main thread, so the
    /// toast is posted to the main looper; failures here must never fault the worker.
    /// </summary>
    public static void ShowToast(Context context, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        try
        {
            var app = context.ApplicationContext ?? context;
            var looper = Looper.MainLooper;
            if (looper is null)
            {
                return;
            }

            new Handler(looper).PostDelayed(new ToastRunnable(app, message), 0);
        }
        catch (Exception)
        {
            // Context/looper unavailable; nothing more we can do off the main thread.
        }
    }

    private sealed class ToastRunnable(Context app, string message) : Java.Lang.Object, Java.Lang.IRunnable
    {
        public void Run()
        {
            try
            {
                Android.Widget.Toast.MakeText(app, message, Android.Widget.ToastLength.Short)?.Show();
            }
            catch (Exception)
            {
                // A toast is advisory; ignore display failures.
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
        bool? desiredCompletion = null)
    {
        using var budget = new CancellationTokenSource(WorkBudget);
        await Operations.WaitAsync(budget.Token).ConfigureAwait(false);
        try
        {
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

    /// <summary>
    /// The app has no main activity, so the only visible foreground screens ask for
    /// POST_NOTIFICATIONS once. The prompt is recorded before it is shown so a rejected
    /// or abandoned dialog never repeats; notifications stay a best-effort enhancement.
    /// </summary>
    public static void RequestNotificationPermissionOnce(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu ||
            activity.CheckSelfPermission(PostNotificationsPermission) == Permission.Granted)
        {
            return;
        }

        try
        {
            var preferences = activity.GetSharedPreferences(NotificationPermissionPreferences, FileCreationMode.Private);
            if (preferences?.GetBoolean(NotificationPermissionAskedKey, false) == true)
            {
                return;
            }

            preferences?.Edit()?.PutBoolean(NotificationPermissionAskedKey, true)?.Apply();
            activity.RequestPermissions([PostNotificationsPermission], NotificationPermissionRequestCode);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag,
                "attachment notification permission request skipped: " + exception.GetType().Name);
        }
    }

    /// <summary>Cache folder whose subtree the manifest's FileProvider already exposes.</summary>
    public const string AttachmentFolder = "mosaic-attachments";

    /// <summary>Low-importance channel used only for widget attachment progress.</summary>
    private const string AttachmentChannelId = "mosaic.attachments";

    /// <summary>Runtime permission required before Android 13 lets the app notify.</summary>
    internal const string PostNotificationsPermission = "android.permission.POST_NOTIFICATIONS";

    /// <summary>Failure notifications relaunch the same download through this broadcast.</summary>
    internal const string RetryAttachmentAction = "app.mosaic.tasks.action.RETRY_ATTACHMENT";
    internal const string ExtraAttachmentOwner = "attachment_owner";

    private const int NotificationPermissionRequestCode = 0x4D4F1851;
    private const string NotificationPermissionPreferences = "mosaic_widget_notifications";
    private const string NotificationPermissionAskedKey = "post_notifications_asked";

    /// <summary>
    /// Downloads one attachment into the app cache. Progress is persisted as a row in
    /// the task detail of the widget that started the download, so the feedback never
    /// depends on notification permission or an activity that Android would refuse to
    /// start from a worker. When POST_NOTIFICATIONS is already granted the same states
    /// are mirrored as notifications.
    /// </summary>
    public static async Task<AttachmentDownloadResult> DownloadAndOpenAttachmentAsync(
        Context context, string attachmentId, string owner, int widgetId, Guid? taskId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        var notificationId = AttachmentNotificationId(attachmentId);
        EnsureAttachmentChannel(context);
        RememberDownloadStatus(context, widgetId, taskId, attachmentId, WidgetDownloadState.Downloading, null);
        if (AttachmentNotificationsAvailable(context))
        {
            PostAttachmentNotification(context, notificationId, BuildDownloadingNotification(context));
        }
        else
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag,
                "attachment notification suppressed id=" + attachmentId + " reason=permission_or_disabled");
        }

        var destination = System.IO.Path.Combine(context.CacheDir!.AbsolutePath!, AttachmentFolder);
        AttachmentDownloadResult result;
        try
        {
            result = await MobileServices.Kernel.DownloadAttachmentAsync(attachmentId, owner, destination, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A replacement request (or system stop) owns the next status write; do not
            // let the cancelled attempt overwrite it with a stale failure.
            CancelAttachmentNotification(context, notificationId);
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Cancelled, null, "attachment.cancelled", 0);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            NotifyAttachmentFailure(context, notificationId, attachmentId, owner,
                AttachmentPrompt(context, AttachmentDownloadOutcome.Failed));
            RememberDownloadStatus(context, widgetId, taskId, attachmentId, WidgetDownloadState.Failed,
                AttachmentFailureReason(context, AttachmentDownloadOutcome.Failed));
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Failed, null, "attachment.failed", 0);
        }

        if (!result.IsSuccess)
        {
            if (result.Outcome == AttachmentDownloadOutcome.Cancelled)
            {
                CancelAttachmentNotification(context, notificationId);
                return result;
            }

            NotifyAttachmentFailure(context, notificationId, attachmentId, owner,
                AttachmentPrompt(context, result.Outcome));
            RememberDownloadStatus(context, widgetId, taskId, attachmentId, WidgetDownloadState.Failed,
                AttachmentFailureReason(context, result.Outcome));
            return result;
        }

        var fileName = System.IO.Path.GetFileName(result.Path!);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = attachmentId;
        }
        TryOpenAttachment(context, result.Path!);
        NotifyAttachmentSuccess(context, notificationId, attachmentId, result.Path!, fileName);
        RememberDownloadStatus(context, widgetId, taskId, attachmentId, WidgetDownloadState.Completed, fileName);
        return result;
    }

    /// <summary>Mirrors the download state into the widget that started it, when there is one.</summary>
    private static void RememberDownloadStatus(Context context, int widgetId, Guid? taskId, string attachmentId,
        WidgetDownloadState state, string? detail)
    {
        if (widgetId < 0 || taskId is not { } taskKey)
        {
            return;
        }

        switch (state)
        {
            case WidgetDownloadState.Completed:
                WidgetDownloadStatusStore.MarkCompleted(context, widgetId, taskKey, attachmentId, detail ?? attachmentId);
                break;
            case WidgetDownloadState.Failed:
                WidgetDownloadStatusStore.MarkFailed(context, widgetId, taskKey, attachmentId, detail ?? string.Empty);
                break;
            default:
                WidgetDownloadStatusStore.MarkDownloading(context, widgetId, taskKey, attachmentId);
                break;
        }
        WidgetRenderer.NotifyRowsChanged(context, widgetId);
    }

    private static string AttachmentPrompt(Context context, AttachmentDownloadOutcome outcome) => outcome switch
    {
        AttachmentDownloadOutcome.NotFound => context.GetString(Resource.String.attachment_not_found),
        AttachmentDownloadOutcome.NotConfigured => context.GetString(Resource.String.attachment_not_configured),
        AttachmentDownloadOutcome.NotSignedIn => context.GetString(Resource.String.attachment_session_expired),
        AttachmentDownloadOutcome.Offline => context.GetString(Resource.String.attachment_offline),
        AttachmentDownloadOutcome.TooLarge => context.GetString(Resource.String.attachment_too_large),
        AttachmentDownloadOutcome.VerificationFailed => context.GetString(Resource.String.attachment_verification_failed),
        _ => context.GetString(Resource.String.attachment_download_failed),
    };

    /// <summary>A short, non-duplicated reason for the widget row's "download failed" line.</summary>
    private static string AttachmentFailureReason(Context context, AttachmentDownloadOutcome outcome) => outcome switch
    {
        AttachmentDownloadOutcome.NotFound => context.GetString(Resource.String.attachment_not_found),
        AttachmentDownloadOutcome.NotConfigured => context.GetString(Resource.String.attachment_not_configured),
        AttachmentDownloadOutcome.NotSignedIn => context.GetString(Resource.String.attachment_session_expired),
        AttachmentDownloadOutcome.Offline => context.GetString(Resource.String.attachment_offline),
        AttachmentDownloadOutcome.TooLarge => context.GetString(Resource.String.attachment_too_large),
        AttachmentDownloadOutcome.VerificationFailed => context.GetString(Resource.String.attachment_verification_failed),
        _ => context.GetString(Resource.String.attachment_status_reason_failed),
    };

    private static bool TryOpenAttachment(Context context, string path)
    {
        try
        {
            var view = AttachmentViewIntent(context, path);
            if (view is null)
            {
                return false;
            }

            context.StartActivity(view);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Background activity starts are restricted on Android 10+; the file is
            // already verified in the cache and the notification points at it.
            return false;
        }
    }

    /// <summary>
    /// Builds the FileProvider ACTION_VIEW intent shared by the immediate open and
    /// the success notification. Returns null when no activity can consume the file.
    /// </summary>
    private static Intent? AttachmentViewIntent(Context context, string path)
    {
        try
        {
            var file = new Java.IO.File(path);
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".fileprovider", file);
            if (uri is null)
            {
                return null;
            }

            var view = new Intent(Intent.ActionView);
            view.SetDataAndType(uri, MimeTypeFor(path));
            view.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            var packageManager = context.PackageManager;
            return packageManager is null || view.ResolveActivity(packageManager) is null ? null : view;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string MimeTypeFor(string path)
    {
        var extension = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var mime = extension.Length == 0 ? null : Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        return string.IsNullOrEmpty(mime) ? "application/octet-stream" : mime;
    }

    /// <summary>
    /// Stable notification and PendingIntent key for one attachment. The first four
    /// GUID bytes are process-independent; the sign bit is cleared because Android
    /// notification ids are signed 32-bit integers.
    /// </summary>
    private static int AttachmentNotificationId(string attachmentId)
    {
        if (!Guid.TryParse(attachmentId, out var guid))
        {
            return 1;
        }

        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);
        var value = BitConverter.ToInt32(bytes[..4]) & 0x7FFFFFFF;
        return value == 0 ? 1 : value;
    }

    private static void EnsureAttachmentChannel(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            var channel = new NotificationChannel(
                AttachmentChannelId,
                context.GetString(Resource.String.attachment_notification_channel),
                NotificationImportance.Low)
            {
                Description = context.GetString(Resource.String.attachment_notification_channel_description),
            };
            channel.EnableVibration(false);
            channel.SetShowBadge(false);
            manager.CreateNotificationChannel(channel);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment channel unavailable: " + exception.GetType().Name);
        }
    }

    private static bool AttachmentNotificationsAvailable(Context context)
    {
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
                context.CheckSelfPermission(PostNotificationsPermission) != Permission.Granted)
            {
                return false;
            }

            return context.GetSystemService(Context.NotificationService) is NotificationManager manager
                && manager.AreNotificationsEnabled();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    
    private static void PostAttachmentNotification(Context context, int notificationId, Notification? notification)
    {
        if (notification is null)
        {
            return;
        }

        try
        {
            if (context.GetSystemService(Context.NotificationService) is NotificationManager manager)
            {
                manager.Notify(notificationId, notification);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment notification not posted: " + exception.GetType().Name);
        }
    }

    private static Notification BuildDownloadingNotification(Context context) =>
        new Notification.Builder(context, AttachmentChannelId)
            .SetSmallIcon(Resource.Drawable.widget_refresh_icon)
            .SetContentTitle(context.GetString(Resource.String.attachment_notification_downloading_title))
            .SetContentText(context.GetString(Resource.String.attachment_downloading))
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .Build();

    private static Notification BuildDownloadedNotification(Context context, string attachmentId, string path, string fileName)
    {
        var builder = new Notification.Builder(context, AttachmentChannelId)
            .SetSmallIcon(Resource.Drawable.ic_check_small)
            .SetContentTitle(context.GetString(Resource.String.attachment_notification_downloaded_title))
            .SetAutoCancel(true);
        var view = AttachmentViewIntent(context, path);
        if (view is null)
        {
            builder.SetContentText(context.GetString(Resource.String.attachment_saved_to_cache));
        }
        else
        {
            builder.SetContentText(DownloadedText(context, fileName));
            var open = PendingIntent.GetActivity(
                context,
                AttachmentNotificationId(attachmentId) ^ 0x11,
                view,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            if (open is not null)
            {
                builder.SetContentIntent(open);
            }
        }

        return builder.Build();
    }

    /// <summary>Fills the single-slot download label without the params-array overload.</summary>
    private static string DownloadedText(Context context, string fileName) =>
        context.GetString(Resource.String.attachment_notification_downloaded_text)
            .Replace("%1$s", fileName, StringComparison.Ordinal);

    private static Notification BuildFailedNotification(Context context, string attachmentId, string owner, string reason)
    {
        var builder = new Notification.Builder(context, AttachmentChannelId)
            .SetSmallIcon(Resource.Drawable.widget_refresh_icon)
            .SetContentTitle(context.GetString(Resource.String.attachment_notification_failed_title))
            .SetContentText(reason)
            .SetAutoCancel(true);
        var retry = RetryPendingIntent(context, attachmentId, owner);
        if (retry is not null)
        {
            builder.SetContentIntent(retry);
#pragma warning disable CA1422 // Notification.Action.Builder is the only non-compat action factory for Notification.Builder on API 26.
            var action = new Notification.Action.Builder(
                Resource.Drawable.widget_refresh_icon,
                new Java.Lang.String(context.GetString(Resource.String.attachment_notification_retry)),
                retry).Build();
#pragma warning restore CA1422
            builder.AddAction(action);
        }

        return builder.Build();
    }

    /// <summary>Points the failed notification back at the same attachment download.</summary>
    private static PendingIntent? RetryPendingIntent(Context context, string attachmentId, string owner)
    {
        var retry = new Intent(context, typeof(AttachmentRetryReceiver));
        retry.SetAction(RetryAttachmentAction);
        retry.PutExtra(AttachmentActionCodec.ExtraAttachmentId, attachmentId);
        retry.PutExtra(ExtraAttachmentOwner, owner);
        return PendingIntent.GetBroadcast(
            context,
            AttachmentNotificationId(attachmentId) ^ 0x22,
            retry,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    private static void NotifyAttachmentSuccess(Context context, int notificationId, string attachmentId, string path, string fileName)
    {
        if (!AttachmentNotificationsAvailable(context))
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment notification suppressed id=" + attachmentId + " reason=permission_or_disabled");
            return;
        }

        PostAttachmentNotification(context, notificationId, BuildDownloadedNotification(context, attachmentId, path, fileName));
    }

    private static void NotifyAttachmentFailure(Context context, int notificationId, string attachmentId, string owner, string reason)
    {
        if (!AttachmentNotificationsAvailable(context))
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment notification suppressed id=" + attachmentId + " reason=permission_or_disabled");
            return;
        }

        PostAttachmentNotification(context, notificationId, BuildFailedNotification(context, attachmentId, owner, reason));
    }

    internal static void CancelAttachmentNotification(Context context, string attachmentId)
    {
        CancelAttachmentNotification(context, AttachmentNotificationId(attachmentId));
    }

    private static void CancelAttachmentNotification(Context context, int notificationId)
    {
        try
        {
            (context.GetSystemService(Context.NotificationService) as NotificationManager)?.Cancel(notificationId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment notification not cancelled: " + exception.GetType().Name);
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

/// <summary>
/// Re-runs the attachment download behind a failure notification's retry action.
/// The notification carries the same attachment id and owner as the widget row, so
/// the worker resumes exactly the download the user first tapped.
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
[IntentFilter(new[] { WidgetRuntime.RetryAttachmentAction })]
public sealed class AttachmentRetryReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }

        var attachmentId = intent.GetStringExtra(AttachmentActionCodec.ExtraAttachmentId);
        var owner = intent.GetStringExtra(WidgetRuntime.ExtraAttachmentOwner);
        if (string.IsNullOrWhiteSpace(attachmentId) || string.IsNullOrWhiteSpace(owner))
        {
            return;
        }

        Android.Util.Log.Info(WidgetDiagnostics.Tag, "attachment retry id=" + attachmentId);
        WidgetRuntime.CancelAttachmentNotification(context, attachmentId);
        WidgetTaskActionWorker.EnqueueAttachmentDownload(context, widgetId: -1, taskId: null, attachmentId, owner);
    }
}
