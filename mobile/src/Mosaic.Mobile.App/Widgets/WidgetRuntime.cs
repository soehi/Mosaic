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

    /// <summary>Cache folder whose subtree the manifest's FileProvider already exposes.</summary>
    public const string AttachmentFolder = "mosaic-attachments";

    /// <summary>
    /// Downloads one attachment into the app cache, then opens it through the
    /// FileProvider with ACTION_VIEW. Every failure path leaves a visible toast and
    /// keeps the attachment row on screen, so the user can tap again to retry.
    /// </summary>
    public static async Task<AttachmentDownloadResult> DownloadAndOpenAttachmentAsync(
        Context context, string attachmentId, string owner, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);

        var destination = System.IO.Path.Combine(context.CacheDir!.AbsolutePath!, AttachmentFolder);
        AttachmentDownloadResult result;
        try
        {
            result = await MobileServices.Kernel.DownloadAttachmentAsync(attachmentId, owner, destination, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Cancelled, null, "attachment.cancelled", 0);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ShowToast(context, AttachmentPrompt(context, AttachmentDownloadOutcome.Failed));
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Failed, null, "attachment.failed", 0);
        }

        if (!result.IsSuccess)
        {
            ShowToast(context, AttachmentPrompt(context, result.Outcome));
            return result;
        }

        ShowToast(context, TryOpenAttachment(context, result.Path!)
            ? context.GetString(Resource.String.attachment_opened)
            : context.GetString(Resource.String.attachment_saved_to_cache));
        return result;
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

    private static bool TryOpenAttachment(Context context, string path)
    {
        try
        {
            var file = new Java.IO.File(path);
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".fileprovider", file);
            if (uri is null)
            {
                return false;
            }

            var view = new Intent(Intent.ActionView);
            view.SetDataAndType(uri, MimeTypeFor(path));
            view.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            var packageManager = context.PackageManager;
            if (packageManager is null || view.ResolveActivity(packageManager) is null)
            {
                return false;
            }

            context.StartActivity(view);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Background activity starts are restricted on Android 10+; the file is
            // already verified in the cache and the toast reports where it landed.
            return false;
        }
    }

    private static string MimeTypeFor(string path)
    {
        var extension = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var mime = extension.Length == 0 ? null : Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        return string.IsNullOrEmpty(mime) ? "application/octet-stream" : mime;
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
