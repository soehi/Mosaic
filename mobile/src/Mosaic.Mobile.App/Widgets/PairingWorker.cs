using System.Net;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Util;
using AndroidX.Work;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Wire;
using OperationCanceledException = System.OperationCanceledException;

namespace Mosaic.Mobile.App.Widgets;

internal static class PendingPairingStore
{
    private const string FileName = "mosaic.mobile.pairing";
    private const string WorkKey = "work";
    private const string CodeKey = "code";
    private const string ExpiresKey = "expires";
    private const string LinkKey = "link";
    private const string ErrorKey = "error";
    private const string ErrorAtKey = "errorAt";
    private static readonly object Gate = new();

    private static ISharedPreferences Prefs(Context context) =>
        context.GetSharedPreferences(FileName, FileCreationMode.Private)!;

    public static void Begin(Context context, string workId, string link)
    {
        lock (Gate)
        {
            Prefs(context).Edit()!.Clear()!.PutString(WorkKey, workId)!.PutString(LinkKey, link)!.Apply();
        }
    }

    public static string? LoadLink(Context context, string workId)
    {
        lock (Gate)
        {
            var prefs = Prefs(context);
            return OwnsLink(prefs, workId) ? prefs.GetString(LinkKey, null) : null;
        }
    }

    public static bool ShowCode(Context context, string workId, PairingRecoveryRecord claim)
    {
        lock (Gate)
        {
            var prefs = Prefs(context);
            if (!OwnsLink(prefs, workId)) return false;
            prefs.Edit()!.PutString(CodeKey, claim.ShortCode)!.PutLong(ExpiresKey, claim.ExpiresAtUnixSeconds)!.Apply();
            return true;
        }
    }

    public static bool Finish(Context context, string workId, string? error)
    {
        lock (Gate)
        {
            var prefs = Prefs(context);
            if (!OwnsLink(prefs, workId)) return false;
            var edit = prefs.Edit()!.Clear()!;
            if (!string.IsNullOrEmpty(error))
            {
                // The timestamp lets a signed-in account stop showing a stale
                // failure after the recovery window; old records without it
                // are treated as stale.
                edit.PutString(ErrorKey, error)!.PutLong(ErrorAtKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            edit.Apply();
            return true;
        }
    }

    public static (string? Code, bool IsPairing, string? Error, DateTimeOffset? ErrorAt) Presentation(Context context)
    {
        lock (Gate)
        {
            var prefs = Prefs(context);
            var expires = prefs.GetLong(ExpiresKey, 0);
            var code = expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? prefs.GetString(CodeKey, null) : null;
            var errorAt = prefs.GetLong(ErrorAtKey, 0);
            return (code, prefs.Contains(LinkKey) && expires == 0, prefs.GetString(ErrorKey, null),
                errorAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(errorAt) : null);
        }
    }

    private static bool OwnsLink(ISharedPreferences prefs, string workId) =>
        // 升级前已入队的任务没有 work 字段，仍可按原链接恢复。
        prefs.Contains(LinkKey) && (prefs.GetString(WorkKey, null) is not { } owner || owner == workId);
}

internal static class PairingRunner
{
    private const string PairingGateName = "mosaic.pairing";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool TryStart(Context context, string? value)
    {
        if (!TryResolveLink(context, value, out var canonicalUrl, out _)) return false;

        var request = new OneTimeWorkRequest.Builder(typeof(PairingWorker)).AddTag("mosaic-pairing").Build();
        PendingPairingStore.Begin(context, request.Id.ToString(), canonicalUrl);
        WorkManager.GetInstance(context).EnqueueUniqueWork(PairingGateName, ExistingWorkPolicy.Replace!, request);
        RenderPending(context);
        return true;
    }

    internal static async Task<bool> RunAsync(Context context, string workId, int attempts, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var link = PendingPairingStore.LoadLink(context, workId);
            if (link is null) return true;
            if (!TryResolveLink(context, link, out var canonicalUrl, out var reference)
                || !ServerAddress.TryNormalize(new Uri(canonicalUrl).GetLeftPart(UriPartial.Authority), out var configuration))
            {
                await FinishAsync(context, workId, WidgetPairingPresentation.ExpiredMessage).ConfigureAwait(false);
                return true;
            }

            var label = string.Join(' ', Build.Manufacturer, Build.Model).Trim();
            if (label.Length > 0)
                configuration = configuration with { DeviceLabel = label };
            var storage = new PairingRecoveryStore(new AndroidSecretStorage(context));
            using var api = new HttpMosaicApi(configuration.BaseUri);
            try
            {
                var claim = await storage.LoadActiveAsync(configuration.NormalizedOrigin, reference,
                    DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false)
                    ?? await ClaimAsync(context, api, configuration, reference, storage, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!PendingPairingStore.ShowCode(context, workId, claim)) return true;
                RenderPending(context);

                await PollAsync(context, workId, api, configuration, claim, cancellationToken).ConfigureAwait(false);
                await storage.DeleteAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException exception) when (attempts < 3 && IsRetryable(exception))
            {
                return false;
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                Log.Warn("MosaicPairing", "pairing failed: " + exception.GetType().Name);
                var message = exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                    ? WidgetPairingPresentation.ExpiredMessage
                    : WidgetPairingPresentation.FailedMessage;
                await FinishAsync(context, workId, message).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<PairingRecoveryRecord> ClaimAsync(Context context, HttpMosaicApi api, ServerConfiguration configuration,
        string reference, PairingRecoveryStore storage, CancellationToken cancellationToken)
    {
        var version = context.PackageManager?.GetPackageInfo(context.PackageName!, 0)?.VersionName;
        var claim = await PostAsync<MobilePairingClaimDto>(api, "claim",
            new MobilePairingClaimRequestDto(reference, configuration.DeviceLabel, version), cancellationToken).ConfigureAwait(false);
        if (claim.DeviceCode is not { } deviceCode || !PairingLink.IsReference(deviceCode)
            || claim.ShortCode is not { Length: 6 } shortCode || !shortCode.All(char.IsAsciiDigit)
            || claim.ExpiresIn is < 1 or > 300 || claim.Interval < 1)
        {
            throw new InvalidDataException("pairing.claim_invalid");
        }

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(claim.ExpiresIn).ToUnixTimeSeconds();
        var record = new PairingRecoveryRecord(configuration.NormalizedOrigin, PairingRecoveryStore.ReferenceDigest(reference),
            deviceCode, shortCode, expiresAt, claim.Interval, PairingRecoveryStage.Claimed, null, null);
        await storage.SaveAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    private static async Task PollAsync(Context context, string workId, HttpMosaicApi api, ServerConfiguration configuration,
        PairingRecoveryRecord claim, CancellationToken cancellationToken)
    {
        var remaining = DateTimeOffset.FromUnixTimeSeconds(claim.ExpiresAtUnixSeconds) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            await FinishAsync(context, workId, WidgetPairingPresentation.ExpiredMessage).ConfigureAwait(false);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining);
        try
        {
            long interval = Math.Max(1, claim.Interval);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(interval, 300)), deadline.Token).ConfigureAwait(false);
                var poll = await PostAsync<DevicePollDto>(api, "poll", new DevicePollRequestDto(claim.DeviceCode), deadline.Token).ConfigureAwait(false);
                switch (poll.Status)
                {
                    case DevicePollStatus.Approved when poll.Session is { } session:
                        await WidgetRuntime.ApplyPairingAsync(context, ct => PendingPairingStore.LoadLink(context, workId) is null
                            ? Task.CompletedTask : SaveSessionAsync(context, configuration, session, ct), cancellationToken).ConfigureAwait(false);
                        await FinishAsync(context, workId, null).ConfigureAwait(false);
                        return;
                    case DevicePollStatus.Expired:
                        await FinishAsync(context, workId, WidgetPairingPresentation.ExpiredMessage).ConfigureAwait(false);
                        return;
                    case DevicePollStatus.Consumed:
                        await FinishAsync(context, workId, WidgetPairingPresentation.ConsumedMessage).ConfigureAwait(false);
                        return;
                    case DevicePollStatus.Denied:
                        await FinishAsync(context, workId, WidgetPairingPresentation.DeniedMessage).ConfigureAwait(false);
                        return;
                    case DevicePollStatus.SlowDown:
                        interval = Math.Max(poll.Interval, interval + 2);
                        break;
                    case DevicePollStatus.Pending:
                        interval = Math.Max(poll.Interval, interval);
                        break;
                    default:
                        throw new InvalidDataException("pairing.poll_invalid");
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await FinishAsync(context, workId, WidgetPairingPresentation.ExpiredMessage).ConfigureAwait(false);
        }
    }

    private static async Task SaveSessionAsync(Context context, ServerConfiguration configuration, SessionDto session, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (session.User?.Id is not { Length: > 0 } id || session.AccessToken is not { Length: > 0 } access
            || session.RefreshToken is not { Length: > 0 } refresh || session.AccessTokenExpiresAt is not { } accessExpiry
            || session.RefreshTokenExpiresAt is not { } refreshExpiry || accessExpiry <= now || refreshExpiry <= now)
        {
            throw new InvalidDataException("pairing.session_invalid");
        }

        var config = new AndroidServerConfigProvider(context);
        var tokens = new TokenStore(new AndroidSecretStorage(context));
        var device = await tokens.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        await tokens.SaveSessionAsync(new StoredSession
        {
            ServerOrigin = configuration.NormalizedOrigin,
            UserId = id,
            AccessToken = access,
            RefreshToken = refresh,
            AccessTokenExpiresAt = accessExpiry,
            RefreshTokenExpiresAt = refreshExpiry,
            DeviceId = device,
            DeviceLabel = configuration.DeviceLabel,
        }, cancellationToken).ConfigureAwait(false);
        if (!config.Save(configuration))
        {
            throw new IOException("无法保存服务器配置。");
        }
    }

    private static bool TryResolveLink(Context context, string? value, out string canonicalUrl, out string reference)
    {
        var metadata = context.PackageManager?.GetApplicationInfo(context.PackageName!, PackageInfoFlags.MetaData)?.MetaData;
        return PairingLink.TryNormalize(value, metadata?.GetString("mosaicAppLinkHost") ?? string.Empty, out canonicalUrl, out reference);
    }

    private static void RenderPending(Context context) =>
        WidgetRuntime.RenderAll(context, CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available()));

    private static async Task FinishAsync(Context context, string workId, string? error)
    {
        if (!PendingPairingStore.Finish(context, workId, error)) return;
        var model = await WidgetRuntime.RefreshAsync(context).ConfigureAwait(false);
        WidgetRuntime.RenderAll(context, model);
    }

    private static bool IsRetryable(HttpRequestException exception) =>
        exception.StatusCode is null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;

    private static async Task<T> PostAsync<T>(HttpMosaicApi api, string action, object body, CancellationToken cancellationToken)
    {
        var response = await api.PostAsync<T>("v1/mobile/pairing/" + action, body, null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.IsSuccess && response.Value is { } value) return value;
        throw new HttpRequestException("pairing." + action, null, response.IsTransportFailure ? null : (HttpStatusCode)response.StatusCode);
    }
}

public sealed class PairingWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    private readonly CancellationTokenSource _stop = new();

    public override Result DoWork()
    {
        try
        {
            var finished = PairingRunner.RunAsync(Application.Context, Id.ToString(), RunAttemptCount, _stop.Token).GetAwaiter().GetResult();
            return finished ? Result.InvokeSuccess() : Result.InvokeRetry();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return Result.InvokeSuccess();
        }
    }

    public override void OnStopped()
    {
        _stop.Cancel();
        base.OnStopped();
    }
}
