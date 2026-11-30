using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Util;
using Android.Runtime;
using AndroidX.Work;
using Mosaic.Mobile.App.Platform;
using Mosaic.Mobile.Core;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using OperationCanceledException = System.OperationCanceledException;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Remembers the pairing code so the widget can show it without opening the app UI.</summary>
internal static class PendingPairingStore
{
    private const string FileName = "mosaic.mobile.pairing";
    private const string CodeKey = "code";
    private const string ExpiresKey = "expires";
    private const string LinkKey = "link";
    private const string ErrorKey = "error";

    private static ISharedPreferences Prefs(Context context) =>
        context.GetSharedPreferences(FileName, FileCreationMode.Private)!;

    public static void SaveLink(Context context, string link) =>
        Prefs(context).Edit()!.PutString(LinkKey, link)!.Apply();

    public static string? LoadLink(Context context) => Prefs(context).GetString(LinkKey, null);

    public static void SaveCode(Context context, string code, long expiresAtUnix) =>
        Prefs(context).Edit()!.PutString(CodeKey, code)!.PutLong(ExpiresKey, expiresAtUnix)!.Apply();

    public static void Clear(Context context) =>
        Prefs(context).Edit()!.Remove(CodeKey)!.Remove(ExpiresKey)!.Remove(LinkKey)!.Remove(ErrorKey)!.Apply();

    public static void SaveError(Context context, string message) =>
        Prefs(context).Edit()!.PutString(ErrorKey, message)!.Remove(CodeKey)!.Apply();

    public static string? LoadError(Context context) => Prefs(context).GetString(ErrorKey, null);

    public static (string Code, long ExpiresAtUnix)? LoadCode(Context context)
    {
        var code = Prefs(context).GetString(CodeKey, null);
        var expires = Prefs(context).GetLong(ExpiresKey, 0);
        return string.IsNullOrWhiteSpace(code) || expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            ? null
            : (code, expires);
    }
}

/// <summary>Runs the whole pairing handshake headlessly; the widget is the only surface.</summary>
internal static class PairingRunner
{
    private static readonly HttpClient Http = new();
    private const string PairingGateName = "mosaic.pairing";

    public static void Start(Context context, Uri origin, string reference)
    {
        PendingPairingStore.Clear(context);
        PendingPairingStore.SaveLink(context, new Uri(origin, "/device/mobile/connect#" + reference).AbsoluteUri);
        var request = new OneTimeWorkRequest.Builder(typeof(PairingWorker))
            .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(5))
            .AddTag("mosaic-pairing")
            .Build();
        WorkManager.GetInstance(context).EnqueueUniqueWork(PairingGateName, ExistingWorkPolicy.Replace!, request);
    }

    internal static async Task<CardModel> RunAsync(Context context, CancellationToken cancellationToken)
    {
        if (PendingPairingStore.LoadCode(context) is { } pending)
        {
            return PairingModel(pending.Code);
        }

        var link = PendingPairingStore.LoadLink(context);
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(link, UriKind.Absolute, out var origin))
        {
            return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
        }

        var reference = origin.Fragment.TrimStart('#');
        if (reference.Length != 43)
        {
            PendingPairingStore.Clear(context);
            return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
        }

        var storage = new PairingRecoveryStore(new AndroidSecretStorage(context));
        var saved = await storage.LoadActiveAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        if (saved is not null)
        {
            return PairingModel(saved.ShortCode);
        }

        var configuration = ServerAddress.TryNormalize(origin.AbsoluteUri, out var normalized)
            ? normalized : throw new InvalidDataException();
        var claim = await PostAsync<Claim>(origin, "claim", new
        {
            reference,
            deviceLabel = string.Join(' ', Build.Manufacturer, Build.Model).Trim(),
            appVersion = typeof(PairingWorker).Assembly.GetName().Version?.ToString(3),
        }, cancellationToken).ConfigureAwait(false);
        if (claim.DeviceCode is not { Length: 43 } || claim.ShortCode is not { Length: 6 } || claim.ExpiresIn is < 1 or > 300)
        {
            throw new InvalidDataException();
        }

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(claim.ExpiresIn).ToUnixTimeSeconds();
        await storage.SaveAsync(new PairingRecoveryRecord(configuration.NormalizedOrigin, PairingRecoveryStore.ReferenceDigest(reference),
            claim.DeviceCode, claim.ShortCode, expiresAt, Math.Clamp(claim.Interval, 2, 10),
            PairingRecoveryStage.Claimed, null, null, claim.ClaimSha256), cancellationToken).ConfigureAwait(false);
        PendingPairingStore.SaveCode(context, claim.ShortCode, expiresAt);
        Log.Info("MosaicPairing", "claimed code=" + claim.ShortCode + " expires=" + expiresAt);
        return PairingModel(claim.ShortCode);
    }

    internal static async Task<CardModel> PollAsync(Context context, CancellationToken cancellationToken)
    {
        var storage = new PairingRecoveryStore(new AndroidSecretStorage(context));
        var saved = await storage.LoadActiveAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            PendingPairingStore.Clear(context);
            return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
        }

        var origin = new Uri(saved.ServerOrigin);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = DateTimeOffset.FromUnixTimeSeconds(saved.ExpiresAtUnixSeconds) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            await ExpireAsync(context, storage).ConfigureAwait(false);
            return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
        }
        deadline.CancelAfter(remaining);
        try
        {
            var interval = Math.Clamp(saved.Interval, 2, 10);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), deadline.Token).ConfigureAwait(false);
                var poll = await PostAsync<DevicePollDto>(origin, "poll", new { deviceCode = saved.DeviceCode }, deadline.Token).ConfigureAwait(false);
                Log.Info("MosaicPairing", "poll status=" + poll.Status);
                if (poll.Status == "approved" && poll.Session is { } session)
                {
                    await SaveSessionAsync(context, ServerAddress.TryNormalize(saved.ServerOrigin, out var configuration) ? configuration : throw new InvalidDataException(), session).ConfigureAwait(false);
                    await storage.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
                    PendingPairingStore.Clear(context);
                    var model = await WidgetRuntime.RefreshAsync(context).ConfigureAwait(false);
                    WidgetRuntime.RenderAll(context, model);
                    return model;
                }
                if (poll.Status is "expired" or "consumed")
                {
                    await ExpireAsync(context, storage).ConfigureAwait(false);
                    return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
                }
                if (poll.Status == "slow_down")
                {
                    interval = Math.Min(interval + 2, 10);
                }
                else if (poll.Status != "pending")
                {
                    throw new InvalidDataException();
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await ExpireAsync(context, storage).ConfigureAwait(false);
            return CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available());
        }
    }

    private static async Task ExpireAsync(Context context, PairingRecoveryStore storage)
    {
        await storage.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
        PendingPairingStore.Clear(context);
    }

    private static async Task SaveSessionAsync(Context context, ServerConfiguration configuration, SessionDto session)
    {
        var now = DateTimeOffset.UtcNow;
        if (session.User?.Id is not { Length: > 0 } id || session.AccessToken is not { Length: > 0 } access
            || session.RefreshToken is not { Length: > 0 } refresh || session.AccessTokenExpiresAt is not { } accessExpiry
            || session.RefreshTokenExpiresAt is not { } refreshExpiry || accessExpiry <= now || refreshExpiry <= now)
        {
            throw new InvalidDataException();
        }

        var config = new AndroidServerConfigProvider(context);
        var tokens = new TokenStore(new AndroidSecretStorage(context));
        var device = await tokens.GetOrCreateDeviceIdAsync(CancellationToken.None).ConfigureAwait(false);
        if (!config.Save(configuration))
        {
            throw new IOException("无法保存服务器配置。");
        }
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
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static CardModel PairingModel(string code) =>
        new(CardState.NeedsSignIn, "配对码 " + code, "在桌面输入这 6 位数字并批准", 0, 0, [], FluidCloudStatus.Available());

    private static async Task<T> PostAsync<T>(Uri origin, string action, object body, CancellationToken cancellationToken)
    {
        using var response = await Http.PostAsJsonAsync(new Uri(origin, "/v1/mobile/pairing/" + action), body, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException();
    }

    private sealed record Claim(string? DeviceCode, string? ShortCode, long ExpiresIn, int Interval, string? ClaimSha256);
}

[Service(Exported = false, Permission = "android.permission.BIND_JOB_SERVICE")]
public sealed class PairingWorker(Context context, WorkerParameters parameters) : Worker(context, parameters)
{
    public override Result DoWork()
    {
        try
        {
            var context = Application.Context;
            if (PendingPairingStore.LoadCode(context) is null)
            {
                var model = PairingRunner.RunAsync(context, CancellationToken.None).GetAwaiter().GetResult();
                WidgetRuntime.RenderAll(context, model);
                if (PendingPairingStore.LoadCode(context) is null)
                {
                    return Result.InvokeFailure();
                }
            }

            var polled = PairingRunner.PollAsync(context, CancellationToken.None).GetAwaiter().GetResult();
            WidgetRuntime.RenderAll(context, polled);
            return PendingPairingStore.LoadCode(context) is null ? Result.InvokeSuccess() : Result.InvokeFailure();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Warn("MosaicPairing", "pairing failed: " + exception.Message);
            PendingPairingStore.SaveError(Application.Context, "配对失败，请重新扫码或检查服务器连接。");
            WidgetRuntime.RenderAll(Application.Context, CardModelBuilder.Status(CardState.NeedsSignIn, FluidCloudStatus.Available()));
            return Result.InvokeFailure();
        }
    }
}
