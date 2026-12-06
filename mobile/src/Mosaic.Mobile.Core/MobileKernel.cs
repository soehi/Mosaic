using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Commands;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Core.Sync;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core;

public sealed record CardActionResult(CommandOutcome Outcome, string Message, CardModel Model, IReadOnlyList<WidgetTaskItem>? WidgetItems = null)
{
    public bool IsSuccess => Outcome is CommandOutcome.Applied or CommandOutcome.Replayed or CommandOutcome.AlreadyApplied or CommandOutcome.Queued;
}
public sealed record WidgetRefreshResult(CardModel Model, IReadOnlyList<WidgetTaskItem>? WidgetItems);

/// <summary>Why an attachment download did or did not produce a local file.</summary>
public enum AttachmentDownloadOutcome
{
    Completed = 0,
    NotFound,
    NotConfigured,
    NotSignedIn,
    Offline,
    TooLarge,
    VerificationFailed,
    Failed,
    Cancelled,
}

/// <summary>
/// Result of a read-only attachment download. <see cref="Path"/> is only set for
/// <see cref="AttachmentDownloadOutcome.Completed"/> and always points at a fully
/// verified, atomically renamed file.
/// </summary>
public sealed record AttachmentDownloadResult(
    AttachmentDownloadOutcome Outcome,
    string? Path,
    string? ErrorCode,
    long SizeBytes)
{
    public bool IsSuccess => Outcome == AttachmentDownloadOutcome.Completed && Path is not null;
}

/// <summary>
/// Formatting helpers for the widget attachment rows. Kept in the shared core so
/// the launcher row and its unit tests agree on the exact file name and size text.
/// </summary>
public static class AttachmentDisplay
{
    /// <summary>One attachment row's text: sanitized file name and localized size.</summary>
    public static string RowLabel(AttachmentMetadata attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return SafeFileName(attachment.FileName) + " · " + FormatSize(attachment.SizeBytes);
    }

    /// <summary>Human-readable byte size with a single fractional digit at most.</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        const double kilo = 1024d;
        if (bytes < kilo)
        {
            return bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " B";
        }

        var value = bytes / kilo;
        var unit = "KB";
        if (value >= kilo)
        {
            value /= kilo;
            unit = "MB";
        }
        if (value >= kilo)
        {
            value /= kilo;
            unit = "GB";
        }
        if (value >= kilo)
        {
            value /= kilo;
            unit = "TB";
        }

        return value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " " + unit;
    }

    /// <summary>
    /// Strips any directory component and unsafe characters, so a server-supplied
    /// name can never escape its download folder.
    /// </summary>
    public static string SafeFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (name.Length == 0)
        {
            return "attachment.bin";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name)
        {
            builder.Append(Array.IndexOf(invalid, character) >= 0 || character is '/' or '\\' ? '_' : character);
        }

        var cleaned = builder.ToString().Trim().Trim('.', ' ');
        if (cleaned.Length == 0)
        {
            return "attachment.bin";
        }

        if (cleaned.Length > 120)
        {
            var extension = Path.GetExtension(cleaned);
            var keep = extension.Length < 20 ? 120 - extension.Length : 120;
            cleaned = cleaned[..keep] + (extension.Length < 20 ? extension : string.Empty);
        }

        return cleaned;
    }
}

/// <summary>
/// Wire shape shared by the widget attachment row (fill-in intent) and the click
/// receiver. Living in the core keeps the intent extras verifiable in unit tests
/// without an Android runtime.
/// </summary>
public static class AttachmentActionCodec
{
    /// <summary>Value stored in the widget row's <c>action</c> extra for an attachment tap.</summary>
    public const string Action = "attachment_download";
    public const string ExtraTaskKey = "task_key";
    public const string ExtraAttachmentId = "attachment_id";

    /// <summary>Extras an attachment row attaches to its fill-in intent.</summary>
    public static IReadOnlyDictionary<string, string> BuildFillInExtras(Guid taskKey, string attachmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExtraTaskKey] = taskKey.ToString("D"),
            [ExtraAttachmentId] = attachmentId,
        };
    }

    /// <summary>
    /// Strictly decodes an attachment tap: the action must match and both the task
    /// key and attachment id must be well-formed GUIDs, so a stray fill-in extra
    /// cannot reach the downloader.
    /// </summary>
    public static bool TryParse(string? action, string? taskKey, string? attachmentId, out AttachmentDownloadRequest request)
    {
        request = null!;
        if (!string.Equals(action, Action, StringComparison.Ordinal))
        {
            return false;
        }

        if (!Guid.TryParse(taskKey, out var taskId) || string.IsNullOrWhiteSpace(attachmentId) || !Guid.TryParse(attachmentId, out _))
        {
            return false;
        }

        request = new AttachmentDownloadRequest(taskId, attachmentId);
        return true;
    }
}

/// <summary>A decoded attachment-row click.</summary>
public sealed record AttachmentDownloadRequest(Guid TaskKey, string AttachmentId);


public interface IFluidCloudAdapterFactory
{
    Mosaic.Mobile.Core.Cards.IFluidCloudAdapter Create();
}

/// <summary>Single v2 composition root. There is no local task editor or main Activity.</summary>
public sealed class MobileKernel : IAsyncDisposable, IDisposable
{
    private readonly IServerConfigProvider _config;
    private readonly SessionManager _session;
    private readonly IMosaicApiFactory _apiFactory;
    /// <summary>Shown when the row body is tapped; only the circle writes a completion.</summary>
    public const string RowHintMessage = "点左侧圆圈标记完成";

    /// <summary>
    /// Widget status line kept while a queued intent is stranded in conflict/blocked.
    /// The local operation is still stored; the sync just could not clear it.
    /// </summary>
    public const string SyncFailureDetail = "同步失败，已保留本地操作";

    /// <summary>Status line shown when a local intent could not be persisted at all.</summary>
    public const string SaveFailureDetail = "保存失败，请重试";

    private readonly string _appDataDirectory;
    private readonly IFluidCloudAdapter _fluidCloud;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private TaskProjection? _projection;
    private TaskProjection? _syncProjection;
    private ProjectionIdentity? _identity;

    // The live subscription lives as long as the process and the signed-in identity.
    private readonly object _streamGate = new();
    private SyncStreamClient? _streamClient;
    private CancellationTokenSource? _streamCancellation;
    private Task? _streamTask;
    private ProjectionIdentity? _streamIdentity;

    public MobileKernel(IServerConfigProvider config, SessionManager session, IMosaicApiFactory apiFactory,
        string appDataDirectory, TimeProvider? time = null, IFluidCloudAdapter? fluidCloud = null)
    {
        _config = config;
        _session = session;
        _apiFactory = apiFactory;
        _appDataDirectory = appDataDirectory;
        _time = time ?? TimeProvider.System;
        _fluidCloud = fluidCloud ?? new UnavailableFluidCloudAdapter();
    }

    public FluidCloudStatus FluidCloud => _fluidCloud.Status;

    public async Task<CardModel> EnqueueTaskIntentAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken) =>
        (await SaveTaskIntentAsync(taskId, action, cancellationToken).ConfigureAwait(false)).Model;

    /// <summary>Commits the task intent and its display state using only local storage.</summary>
    public Task<CardActionResult> SaveTaskIntentAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken) =>
        SaveTaskIntentAsync(taskId, action, expectedOwner: null, cancellationToken);

    public async Task<CardActionResult> SaveTaskIntentAsync(Guid taskId, TaskAction action, string? expectedOwner, CancellationToken cancellationToken,
        bool? desiredCompletion = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configuration, session, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                var missing = StatusWithoutProjection(configuration, session);
                return new CardActionResult(CommandOutcome.NotReady, "未保存：" + (missing.Detail ?? "未绑定账号"), missing);
            }

            if (expectedOwner is not null && projection.OwnerKey != expectedOwner)
            {
                var current = await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
                return new CardActionResult(CommandOutcome.NotFound, "任务不在当前账号投影中", current);
            }

            var deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var queued = await projection.EnqueueIntentAsync(taskId, action, deviceId, _time.GetUtcNow(), desiredCompletion, cancellationToken)
                    .ConfigureAwait(false);
                var model = await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
                return new CardActionResult(queued.Outcome, queued.Message, model with { Detail = queued.Message });
            }
            catch (ProjectionStorageException)
            {
                // A local write failed (read-only/locked/full database). Previously the
                // exception escaped into the widget worker and was swallowed after
                // retries; surface a visible status instead of ending silently.
                CardModel failure;
                try
                {
                    failure = (await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false))
                        with { Detail = SaveFailureDetail };
                }
                catch (ProjectionStorageException)
                {
                    failure = CardModelBuilder.Status(CardState.Offline, _fluidCloud.Status, SaveFailureDetail);
                }
                return new CardActionResult(CommandOutcome.NotReady, SaveFailureDetail, failure);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CardModel> SynchronizeAsync(CancellationToken cancellationToken) =>
        (await RunSyncAsync(null, cancellationToken).ConfigureAwait(false)).Model;

    public async Task<(CardModel Model, bool Retry)> SynchronizeInBackgroundAsync(CancellationToken cancellationToken)
    {
        var (model, result, _) = await RunSyncAsync(null, cancellationToken).ConfigureAwait(false);
        return (model, result?.Outcome is SyncActionOutcome.Queued or SyncActionOutcome.Offline
            or SyncActionOutcome.Unknown or SyncActionOutcome.RateLimited);
    }

    public async Task ChangeSessionAsync(Func<CancellationToken, Task> saveSession, CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await saveSession(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            _syncGate.Release();
        }

        // A different account (or a signed-out store) replaces the subscription
        // immediately; the old connection is cancelled before the new one starts.
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        var session = configuration is null ? null : await _session.ReadLocalAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (configuration is not null && session?.State == SessionState.SignedIn)
        {
            var deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            StartSyncStream(configuration, session, deviceId);
        }
        else
        {
            CancelSyncStream();
        }
    }

    /// <summary>
    /// Cancels and awaits the live subscription. The host calls this when its
    /// lifetime ends; process death releases the socket through the same path.
    /// </summary>
    public async Task StopSyncStreamAsync()
    {
        Task? task;
        CancellationTokenSource? cancellation;
        lock (_streamGate)
        {
            task = _streamTask;
            cancellation = _streamCancellation;
            _streamTask = null;
            _streamCancellation = null;
            _streamClient = null;
            _streamIdentity = null;
        }

        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped by a concurrent call.
        }

        try
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }
        catch
        {
            // The stream never surfaces failures to its host.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await StopSyncStreamAsync().ConfigureAwait(false);

    public void Dispose()
    {
        CancellationTokenSource? cancellation;
        lock (_streamGate)
        {
            cancellation = _streamCancellation;
            _streamCancellation = null;
            _streamTask = null;
            _streamClient = null;
            _streamIdentity = null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    public async Task<CardModel> ReadCachedModelAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configuration, session, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            if (projection is null)
            {
                return StatusWithoutProjection(configuration, session);
            }

            var cached = await BuildAsync(projection, configuration!, session!, cancellationToken).ConfigureAwait(false);
            return await ApplySyncFailureDetailAsync(cached, projection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SyncedTask>> ReadTasksAsync(WidgetTaskGroup group, int limit, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            return projection is null ? [] : await projection.ListForWidgetAsync(group, limit, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<IReadOnlyList<CardTaskRow>> ReadWidgetRowsAsync(string owner, CancellationToken cancellationToken) =>
        ReadWidgetRowsAsync(owner, archived: false, cancellationToken);

    public async Task<IReadOnlyList<CardTaskRow>> ReadWidgetRowsAsync(string owner, bool archived, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            return projection is not null && projection.OwnerKey == owner
                ? await projection.ListWidgetRowsAsync(archived, cancellationToken).ConfigureAwait(false) : [];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Header of the expanded widget detail. Notes only; attachments are rendered
    /// as their own tappable rows by <see cref="ReadWidgetAttachmentsAsync"/>. A
    /// task with neither notes nor attachments has no detail, matching the
    /// pre-attachment behaviour.
    /// </summary>
    public async Task<(string Title, string Notes)?> ReadWidgetDetailAsync(Guid taskId, string owner, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            var task = projection is not null && projection.OwnerKey == owner
                ? await projection.FindAsync(taskId, cancellationToken).ConfigureAwait(false) : null;
            if (task is null || task.IsArchived)
            {
                return null;
            }

            var notes = TaskPayload.ReadNotes(task.PayloadJson);
            var attachments = await projection!.GetAttachmentsAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (notes is null && attachments.Count == 0)
            {
                return null;
            }

            return (task.Title, notes ?? string.Empty);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Attachment rows for the expanded widget detail, in projection order. Empty
    /// when the task is missing, archived, owned by someone else, or has none.
    /// </summary>
    public async Task<IReadOnlyList<AttachmentMetadata>> ReadWidgetAttachmentsAsync(
        Guid taskId, string owner, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            var task = projection is not null && projection.OwnerKey == owner
                ? await projection.FindAsync(taskId, cancellationToken).ConfigureAwait(false) : null;
            if (task is null || task.IsArchived)
            {
                return [];
            }

            return await projection!.GetAttachmentsAsync(taskId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Downloads one attachment into <paramref name="destinationDirectory"/> using
    /// the stored session, verifies the declared size and SHA-256, then renames the
    /// <c>.part</c> temp file into place. A verification failure or transport error
    /// leaves no partial file behind and reports a retryable outcome.
    /// </summary>
    public async Task<AttachmentDownloadResult> DownloadAttachmentAsync(
        string attachmentId, string owner, string destinationDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        AttachmentMetadata? attachment;
        ServerConfiguration? configuration;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (openedConfiguration, _, projection) = await OpenCachedProjectionAsync(cancellationToken).ConfigureAwait(false);
            configuration = openedConfiguration;
            attachment = projection is not null && projection.OwnerKey == owner
                ? await projection.GetAttachmentAsync(attachmentId, cancellationToken).ConfigureAwait(false) : null;
        }
        finally
        {
            _gate.Release();
        }

        if (configuration is null)
        {
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.NotConfigured, null, "attachment.not_configured", 0);
        }

        // The projection row is the only source of the expected size and hash.
        if (attachment is null)
        {
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.NotFound, null, "attachment.not_found", 0);
        }

        if (!Guid.TryParse(attachment.Id, out var parsedId))
        {
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.NotFound, null, "attachment.id_invalid", 0);
        }

        var restore = await _session.RestoreAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (restore.State != SessionState.SignedIn)
        {
            var outcome = restore.State switch
            {
                SessionState.Expired or SessionState.SignedOut => AttachmentDownloadOutcome.NotSignedIn,
                _ => AttachmentDownloadOutcome.Failed,
            };
            return new AttachmentDownloadResult(outcome, null, restore.ErrorCode ?? "attachment.session_unavailable", attachment.SizeBytes);
        }

        var transport = new MosaicSyncTransport(_apiFactory.Create(configuration.BaseUri), _session);
        var response = await transport
            .DownloadAttachmentAsync(attachment.Id, attachment.SizeBytes, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccess || response.Value is null)
        {
            return new AttachmentDownloadResult(MapDownloadFailure(response), null, response.ErrorCode, attachment.SizeBytes);
        }

        var bytes = response.Value;
        var folder = Path.Combine(destinationDirectory, parsedId.ToString("N"));
        var fileName = AttachmentDisplay.SafeFileName(attachment.FileName);
        var finalPath = Path.Combine(folder, fileName);
        var partPath = finalPath + ".part";

        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(partPath, bytes, cancellationToken).ConfigureAwait(false);

            var length = new FileInfo(partPath).Length;
            if (length != attachment.SizeBytes)
            {
                TryDelete(partPath);
                return new AttachmentDownloadResult(AttachmentDownloadOutcome.VerificationFailed, null, "attachment.size_mismatch", length);
            }

            string actual;
            await using (var stream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false))
                    .ToLowerInvariant();
            }

            if (!string.Equals(actual, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(partPath);
                return new AttachmentDownloadResult(AttachmentDownloadOutcome.VerificationFailed, null, "attachment.hash_mismatch", length);
            }

            File.Move(partPath, finalPath, overwrite: true);
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Completed, finalPath, null, length);
        }
        catch (OperationCanceledException)
        {
            TryDelete(partPath);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDelete(partPath);
            return new AttachmentDownloadResult(AttachmentDownloadOutcome.Failed, null, "attachment.write_failed", attachment.SizeBytes);
        }
    }

    private static AttachmentDownloadOutcome MapDownloadFailure<T>(SyncTransportResult<T> response) => response.Failure switch
    {
        SyncTransportFailure.Cancelled => AttachmentDownloadOutcome.Cancelled,
        SyncTransportFailure.SessionExpired => AttachmentDownloadOutcome.NotSignedIn,
        SyncTransportFailure.Rejected when response.StatusCode == 404 => AttachmentDownloadOutcome.NotFound,
        SyncTransportFailure.Rejected when response.StatusCode == 413 => AttachmentDownloadOutcome.TooLarge,
        SyncTransportFailure.NotSent when response.StatusCode == 0 => AttachmentDownloadOutcome.Offline,
        _ => AttachmentDownloadOutcome.Failed,
    };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async Task<CardModel> RefreshAsync(CancellationToken cancellationToken) => await SynchronizeAsync(cancellationToken).ConfigureAwait(false);

    public async Task<WidgetRefreshResult> RefreshWidgetAsync(CancellationToken cancellationToken)
    {
        var model = await SynchronizeAsync(cancellationToken).ConfigureAwait(false);
        var items = await ReadTasksAsync(WidgetTaskGroup.All, 10_000, cancellationToken).ConfigureAwait(false);
        return new WidgetRefreshResult(model, items.Select(ToWidgetItem).ToList());
    }

    public async Task<CardActionResult> ExecuteAsync(Guid taskId, CardAction action, CancellationToken cancellationToken)
    {
        if (action == CardAction.Refresh)
        {
            return new CardActionResult(CommandOutcome.Applied, "已刷新", await RefreshAsync(cancellationToken).ConfigureAwait(false));
        }

        if (!CardActionCodec.TryParseTaskAction(action, out var taskAction))
        {
            return new CardActionResult(CommandOutcome.Protocol, "不支持的操作", CardModelBuilder.Status(CardState.Unavailable, _fluidCloud.Status));
        }

        return await ApplyTaskActionAsync(taskId, taskAction, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CardActionResult> ApplyTaskActionAsync(Guid taskId, TaskAction action, CancellationToken cancellationToken)
    {
        var queued = await SaveTaskIntentAsync(taskId, action, cancellationToken).ConfigureAwait(false);
        if (!queued.IsSuccess)
        {
            return queued;
        }

        var (model, result, items) = await RunSyncAsync(queued.Model.OwnerKey, cancellationToken).ConfigureAwait(false);
        var (outcome, message) = result?.Outcome switch
        {
            SyncActionOutcome.Completed => (CommandOutcome.Applied, action == TaskAction.Archive ? "已归档并同步" : "已标记完成并同步"),
            SyncActionOutcome.Queued or SyncActionOutcome.Offline => (CommandOutcome.Queued, "已保存，等待自动同步"),
            SyncActionOutcome.Unknown => (CommandOutcome.Queued, "已保存，正在确认同步结果"),
            SyncActionOutcome.RateLimited => (CommandOutcome.Queued, "已保存，稍后自动重试"),
            SyncActionOutcome.Conflict => (CommandOutcome.Conflict, "任务已在电脑端修改，请刷新后重试"),
            SyncActionOutcome.Cancelled => (CommandOutcome.Queued, "已保存，稍后自动同步"),
            SyncActionOutcome.SessionExpired => (CommandOutcome.SessionExpired, "会话已失效，请重新扫码绑定"),
            SyncActionOutcome.CapabilityUnsupported => (CommandOutcome.CapabilityUnsupported, "服务端不支持同步协议 v2，请升级服务端"),
            _ => (CommandOutcome.ServerError, "同步失败，已保留本地操作"),
        };
        return new CardActionResult(outcome, message, model with { Detail = message }, items);
    }

    private async Task<(CardModel Model, SyncRunResult? Result, IReadOnlyList<WidgetTaskItem>? Items)> RunSyncAsync(
        string? expectedOwner, CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
            var session = configuration is null ? null : await _session.RestoreAsync(configuration, cancellationToken).ConfigureAwait(false);
            TaskProjection? projection;
            string deviceId;
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                projection = await OpenProjectionAsync(configuration, session, cancellationToken).ConfigureAwait(false);
                if (projection is null || (expectedOwner is not null && projection.OwnerKey != expectedOwner))
                {
                    var outcome = session?.State == SessionState.Expired ? new SyncRunResult(SyncActionOutcome.SessionExpired, session.ErrorCode) : null;
                    var status = StatusWithoutProjection(configuration, session);
                    return (status with { ServerReachable = session?.Offline == true ? false : null }, outcome, null);
                }

                _syncProjection = projection;
                deviceId = await _session.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }

            // The first successful projection open is what turns the account
            // "active"; from then on the process keeps a live subscription.
            StartSyncStream(configuration!, session!, deviceId);

            var transport = new MosaicSyncTransport(_apiFactory.Create(configuration!.BaseUri), _session);
            var coordinator = new SyncCoordinator(transport, _time);
            var result = await coordinator.SynchronizeAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome == SyncActionOutcome.SessionExpired)
            {
                CancelSyncStream();
                return (CardModelBuilder.Status(CardState.SessionExpired, _fluidCloud.Status, "会话已失效，请重新扫码绑定") with { ServerReachable = true }, result, null);
            }
            if (result.Outcome == SyncActionOutcome.CapabilityUnsupported)
            {
                return (CardModelBuilder.Status(CardState.Unavailable, _fluidCloud.Status,
                    "服务端不支持同步协议 v2；请升级服务端后重试") with { ServerReachable = true }, result, null);
            }

            var model = await BuildAsync(projection, configuration, session!, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is SyncActionOutcome.Offline or SyncActionOutcome.Unknown)
            {
                model = model with { Detail = "离线：显示上次同步的数据" };
            }
            // A conflict/blocked intent survives the run; keep its visible failure
            // status instead of letting the redraw replace it with the default count.
            model = await ApplySyncFailureDetailAsync(model, projection, cancellationToken).ConfigureAwait(false);
            model = model with { ServerReachable = result.Outcome switch
            {
                SyncActionOutcome.Completed or SyncActionOutcome.Queued or SyncActionOutcome.Conflict
                    or SyncActionOutcome.RateLimited or SyncActionOutcome.Rejected => true,
                SyncActionOutcome.Offline or SyncActionOutcome.Unknown => false,
                _ => null,
            } };
            await _fluidCloud.PublishAsync(model, cancellationToken).ConfigureAwait(false);
            var items = expectedOwner is null ? null : (await projection.ListForWidgetAsync(WidgetTaskGroup.All, 10_000, cancellationToken)
                .ConfigureAwait(false)).Select(ToWidgetItem).ToList();
            return (model, result, items);
        }
        finally
        {
            try
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (_syncProjection is not null && _syncProjection != _projection)
                    {
                        await _syncProjection.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    _syncProjection = null;
                    _gate.Release();
                }
            }
            finally
            {
                _syncGate.Release();
            }
        }
    }

    public async Task<IReadOnlyList<WidgetTaskItem>> ListWidgetItemsAsync(CancellationToken cancellationToken)
    {
        var tasks = await ReadTasksAsync(WidgetTaskGroup.All, 10_000, cancellationToken).ConfigureAwait(false);
        return tasks.Select(ToWidgetItem).ToList();
    }

    /// <summary>
    /// Starts the per-account subscription exactly once. A different signed-in
    /// identity stops the old loop and starts a new one; the old task is left to
    /// cancel and dispose itself so this never waits on the caller's own loop.
    /// </summary>
    private void StartSyncStream(ServerConfiguration configuration, SessionRestoreResult session, string deviceId)
    {
        if (session.State != SessionState.SignedIn || string.IsNullOrEmpty(session.UserId))
        {
            CancelSyncStream();
            return;
        }

        var identity = ProjectionIdentity.Create(configuration.NormalizedOrigin, session.UserId!);
        CancellationTokenSource? previous;
        SyncStreamClient client;
        CancellationTokenSource cancellation;
        lock (_streamGate)
        {
            if (_streamClient is not null && _streamIdentity == identity)
            {
                return;
            }

            previous = _streamCancellation;
            cancellation = new CancellationTokenSource();
            client = new SyncStreamClient(
                configuration.BaseUri,
                deviceId,
                ProbeStreamSupportAsync,
                ReadStreamAccessAsync,
                ReadStreamLocalStateAsync,
                RunStreamSyncAsync);
            _streamClient = client;
            _streamCancellation = cancellation;
            _streamIdentity = identity;
            _streamTask = null;
        }

        var task = Task.Run(() => HostSyncStreamAsync(client, cancellation));
        lock (_streamGate)
        {
            if (ReferenceEquals(_streamClient, client))
            {
                _streamTask = task;
            }
        }

        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A concurrent stop already disposed it.
        }
    }

    /// <summary>
    /// Runs one subscription and clears the composition slot when it ends, so a
    /// later sync for the same identity can start a fresh loop instead of
    /// inheriting a dead one.
    /// </summary>
    private async Task HostSyncStreamAsync(SyncStreamClient client, CancellationTokenSource cancellation)
    {
        try
        {
            await client.RunAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch
        {
            // RunAsync already contains failures; this is the outer guard.
        }
        finally
        {
            lock (_streamGate)
            {
                if (ReferenceEquals(_streamClient, client))
                {
                    _streamClient = null;
                    _streamCancellation = null;
                    _streamTask = null;
                    _streamIdentity = null;
                }
            }

            cancellation.Dispose();
        }
    }

    private void CancelSyncStream()
    {
        CancellationTokenSource? cancellation;
        lock (_streamGate)
        {
            cancellation = _streamCancellation;
            _streamCancellation = null;
            _streamTask = null;
            _streamClient = null;
            _streamIdentity = null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    /// <summary>
    /// <c>true</c> when the server advertises <c>stream</c>, <c>false</c> when it
    /// does not, <c>null</c> when capabilities cannot be read (offline) and the
    /// attempt should be retried under backoff.
    /// </summary>
    private async Task<bool?> ProbeStreamSupportAsync(CancellationToken cancellationToken)
    {
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        if (configuration is null)
        {
            return false;
        }

        var transport = new MosaicSyncTransport(_apiFactory.Create(configuration.BaseUri), _session);
        var capabilities = await transport.CapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (capabilities.Failure == SyncTransportFailure.CapabilityUnsupported)
        {
            return false;
        }

        if (!capabilities.IsSuccess)
        {
            return null;
        }

        return capabilities.Value!.Features?.Contains(SyncStreamClient.Feature, StringComparer.Ordinal) == true;
    }

    private async Task<SyncStreamAccess> ReadStreamAccessAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        if (configuration is null)
        {
            return new SyncStreamAccess(false, null);
        }

        var session = await _session.RestoreAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (session.State != SessionState.SignedIn)
        {
            return new SyncStreamAccess(false, null);
        }

        if (forceRefresh)
        {
            var outcome = await _session.RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (outcome == RefreshOutcome.SessionExpired)
            {
                return new SyncStreamAccess(false, null);
            }
        }

        var token = await _session.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        return new SyncStreamAccess(true, token);
    }

    private async Task<SyncStreamLocalState?> ReadStreamLocalStateAsync(CancellationToken cancellationToken)
    {
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        var session = configuration is null ? null : await _session.ReadLocalAsync(configuration, cancellationToken).ConfigureAwait(false);
        if (configuration is null || session?.State != SessionState.SignedIn)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var projection = await OpenProjectionAsync(configuration, session, cancellationToken).ConfigureAwait(false);
            return projection is null ? null : new SyncStreamLocalState(projection.Epoch, projection.Cursor);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunStreamSyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunSyncAsync(null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A failed stream-triggered run is already recorded by its own outcome;
            // the scheduled and manual paths stay unaffected.
        }
    }

    private CardModel StatusWithoutProjection(ServerConfiguration? configuration, SessionRestoreResult? session)
    {
        var state = configuration is null ? CardState.NeedsConfiguration
            : session?.State switch
            {
                SessionState.SignedOut => CardState.NeedsSignIn,
                SessionState.Expired => CardState.SessionExpired,
                SessionState.Unavailable => CardState.Unavailable,
                _ => CardState.Offline,
            };
        return CardModelBuilder.Status(state, _fluidCloud.Status,
            state == CardState.Offline ? "离线：显示当前账号的已保存任务" : null);
    }

    private async Task<(ServerConfiguration? Configuration, SessionRestoreResult? Session, TaskProjection? Projection)> OpenCachedProjectionAsync(
        CancellationToken cancellationToken)
    {
        var configuration = await _config.GetAsync(cancellationToken).ConfigureAwait(false);
        var session = configuration is null ? null : await _session.ReadLocalAsync(configuration, cancellationToken).ConfigureAwait(false);
        return (configuration, session, await OpenProjectionAsync(configuration, session, cancellationToken).ConfigureAwait(false));
    }

    // The caller holds _gate only for local work. A sync keeps its projection
    // alive while another account opens its own cache.
    private async Task<TaskProjection?> OpenProjectionAsync(ServerConfiguration? configuration,
        SessionRestoreResult? session, CancellationToken cancellationToken)
    {
        if (configuration is null || session?.State != SessionState.SignedIn)
        {
            return null;
        }

        var identity = ProjectionIdentity.Create(configuration.NormalizedOrigin, session.UserId!);
        if (_projection is not null && _identity == identity)
        {
            return _projection;
        }

        if (_projection is not null && _projection != _syncProjection)
        {
            await _projection.DisposeAsync().ConfigureAwait(false);
        }
        _projection = null;

        if (_syncProjection?.OwnerKey == identity.OwnerKey)
        {
            _projection = _syncProjection;
        }
        else
        {
            var open = await TaskProjection.OpenAsync(identity, _appDataDirectory, cancellationToken).ConfigureAwait(false);
            if (!open.IsOpened)
            {
                return null;
            }
            _projection = open.Projection;
        }
        _identity = identity;
        return _projection;
    }

    private async Task<CardModel> BuildAsync(TaskProjection projection, ServerConfiguration configuration,
        SessionRestoreResult session, CancellationToken cancellationToken)
    {
        var display = await projection.ReadDisplayAsync(cancellationToken).ConfigureAwait(false);
        var counts = display.Counts;
        var rows = display.Tasks.Where(task => !task.IsArchived).Take(CardModelBuilder.RowLimit)
                                                .Select(task => new CardTaskRow(task.Id, ShortenTitle(task.Title), task.IsCompleted, TaskPayload.ReadNotes(task.PayloadJson) is not null)).ToList();
        var fluid = _fluidCloud.Status;
        var model = counts.Visible == 0
            ? CardModelBuilder.Empty(fluid)
            : CardModelBuilder.Ready(counts, rows, fluid);
        return model with
        {
            OwnerKey = projection.OwnerKey,
            RenderVersion = display.RenderVersion,
            AccountName = session.UserId ?? string.Empty,
            ServerName = configuration.BaseUri.Host,
        };
    }

    /// <summary>
    /// True while any queued intent is stranded in conflict/blocked. Such an intent is
    /// not retried automatically, so its failure must stay visible across redraws.
    /// </summary>
    private static async Task<bool> HasUnresolvedSyncFailureAsync(TaskProjection projection, CancellationToken cancellationToken)
    {
        var commands = await projection.ListCommandsAsync(cancellationToken).ConfigureAwait(false);
        return commands.Any(command => command.State is "conflict" or "blocked");
    }

    private static async Task<CardModel> ApplySyncFailureDetailAsync(CardModel model, TaskProjection projection,
        CancellationToken cancellationToken)
    {
        return await HasUnresolvedSyncFailureAsync(projection, cancellationToken).ConfigureAwait(false)
            ? model with { Detail = SyncFailureDetail }
            : model;
    }

    private static WidgetTaskItem ToWidgetItem(SyncedTask task) => new(task.Id, task.Title, task.IsCompleted,
        task.ArchivedAtUtc, task.UpdatedAtUtc);

    private static string ShortenTitle(string value) => value.Length <= 120 ? value : value[..120] + "…";
}
