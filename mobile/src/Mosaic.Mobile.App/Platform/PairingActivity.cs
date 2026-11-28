using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Widget;
using Mosaic.Mobile.App.Widgets;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Configuration;
using Mosaic.Mobile.Wire;
using OperationCanceledException = System.OperationCanceledException;

namespace Mosaic.Mobile.App.Platform;

[Activity(Name = "app.mosaic.tasks.PairingActivity", Exported = true, ExcludeFromRecents = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class PairingActivity : Activity
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024,
    };
    private static readonly SemaphoreSlim PairingGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _ = ConnectAsync(_lifetime.Token);
    }

    protected override void OnDestroy()
    {
        _lifetime.Cancel();
        base.OnDestroy();
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var inset = (int)(24 * Resources!.DisplayMetrics!.Density);
        content.SetPadding(inset, inset, inset, inset);
        content.AddView(new TextView(this) { Text = "连接 Mosaic 手机组件", TextSize = 24 });
        var status = new TextView(this) { Text = "正在恢复或验证配对…", TextSize = 16 };
        content.AddView(status);
        var close = new Button(this) { Text = "关闭" };
        close.Click += (_, _) => Finish();
        content.AddView(close);
        SetContentView(content);

        try
        {
            await PairingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var storage = new PairingRecoveryStore(new AndroidSecretStorage(ApplicationContext ?? this));
                var saved = await storage.LoadActiveAsync(DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                if (saved is not null)
                {
                    await ResumeAsync(saved, storage, status, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var (origin, reference) = ParseLink();
                await VerifyAssociationAsync(origin, cancellationToken).ConfigureAwait(false);
                var configuration = Normalize(origin);
                var claim = await PostAsync<Claim>(origin, "claim", new
                {
                    reference,
                    deviceLabel = string.Join(' ', Build.Manufacturer, Build.Model).Trim(),
                    appVersion = typeof(PairingActivity).Assembly.GetName().Version?.ToString(3),
                }, cancellationToken).ConfigureAwait(false);
                ValidateClaim(claim);
                var expires = DateTimeOffset.UtcNow.AddSeconds(claim.ExpiresIn);
                var pending = new PairingRecoveryRecord(configuration.NormalizedOrigin, PairingRecoveryStore.ReferenceDigest(reference),
                    claim.DeviceCode!, claim.ShortCode!, expires.ToUnixTimeSeconds(), Math.Clamp(claim.Interval, 2, 10),
                    PairingRecoveryStage.Claimed, null, null, claim.ClaimSha256);
                await storage.SaveAsync(pending, CancellationToken.None).ConfigureAwait(false);
                status.Text = $"配对码 {claim.ShortCode}\n在桌面输入这 6 位数字并批准。";
                await ResumeAsync(pending, storage, status, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                PairingGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (PairingExpiredException)
        {
            await new PairingRecoveryStore(new AndroidSecretStorage(ApplicationContext ?? this)).DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            status.Text = "配对已过期，请重新扫描二维码。";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidDataException
            or JsonException or Java.Lang.Exception or IOException or CryptographicException or UnauthorizedAccessException
            or InvalidOperationException or SecretStorageException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                status.Text = "配对尚未完成，状态已安全保存。可重新打开此页面继续，或重新扫描二维码。";
            }
        }
    }

    private async Task ResumeAsync(PairingRecoveryRecord saved, PairingRecoveryStore storage, TextView status, CancellationToken cancellationToken)
    {
        var origin = new Uri(saved.ServerOrigin);
        if (saved.ReferenceSha256.Length != 64 || !saved.ReferenceSha256.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException();
        }

        var configuration = Normalize(origin);
        if (saved.Stage is PairingRecoveryStage.ConfirmedResponseLost or PairingRecoveryStage.ConfigurationFailed && saved.Session is not null)
        {
            await CommitAsync(saved, storage, configuration, status, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(DateTimeOffset.FromUnixTimeSeconds(saved.ExpiresAtUnixSeconds) - DateTimeOffset.UtcNow);
        try
        {
            await storage.SaveAsync(saved with { Stage = saved.Stage == PairingRecoveryStage.Claimed
                ? PairingRecoveryStage.ClaimedPollLost : saved.Stage }, CancellationToken.None).ConfigureAwait(false);
            var session = await WaitForApprovalAsync(origin, saved, deadline.Token).ConfigureAwait(false);
            var confirmed = saved with { Stage = PairingRecoveryStage.ConfirmedResponseLost, Session = session, ErrorCode = null };
            await storage.SaveAsync(confirmed, CancellationToken.None).ConfigureAwait(false);
            await CommitAsync(confirmed, storage, configuration, status, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PairingExpiredException();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await storage.SaveAsync(saved with { Stage = PairingRecoveryStage.ClaimedPollLost, ErrorCode = "pairing.response_lost" }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CommitAsync(PairingRecoveryRecord pending, PairingRecoveryStore storage, ServerConfiguration configuration, TextView status, CancellationToken cancellationToken)
    {
        if (pending.Session is null)
        {
            throw new InvalidDataException();
        }

        await storage.SaveAsync(pending with { Stage = PairingRecoveryStage.ConfigurationFailed, ErrorCode = "pairing.configuration_pending" }, CancellationToken.None).ConfigureAwait(false);
        await WidgetRuntime.ApplyPairingAsync(ApplicationContext ?? this,
            token => SaveSessionAsync(configuration, pending.Session, token), cancellationToken).ConfigureAwait(false);
        await storage.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
        status.Text = "已连接，正在读取服务器任务…";
        var model = await WidgetRuntime.RefreshAsync(ApplicationContext ?? this).ConfigureAwait(false);
        WidgetRuntime.RenderAll(ApplicationContext ?? this, model);
        if (!cancellationToken.IsCancellationRequested)
        {
            status.Text = model.State is CardState.Ready or CardState.Empty ? "已同步。请从桌面小组件列表添加 Mosaic。" : "已连接。" + model.Detail;
        }
    }

    private (Uri Origin, string Reference) ParseLink()
    {
        var application = PackageManager?.GetApplicationInfo(PackageName!, PackageInfoFlags.MetaData);
        var host = application?.MetaData?.GetString("mosaicAppLinkHost");
        if (Intent?.Action != Intent.ActionView || !Uri.TryCreate(Intent.DataString, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || !uri.IsDefaultPort
            || !string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath != "/device/mobile/connect" || uri.Query.Length != 0
            || uri.Fragment is not { Length: 44 } fragment
            || !fragment[1..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            throw new InvalidDataException();
        }

        return (new Uri(uri.GetLeftPart(UriPartial.Authority)), fragment[1..]);
    }

    private async Task VerifyAssociationAsync(Uri origin, CancellationToken cancellationToken)
    {
        var package = PackageManager!.GetPackageInfo(PackageName!,
            OperatingSystem.IsAndroidVersionAtLeast(28) ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures);
        var signatures = OperatingSystem.IsAndroidVersionAtLeast(28) ? package?.SigningInfo?.GetApkContentsSigners() : package?.Signatures;
        var actual = signatures?.Select(signature => Convert.ToHexString(SHA256.HashData(signature.ToByteArray()!))).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        using var response = await Http.GetAsync(new Uri(origin, "/.well-known/assetlinks.json"), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var statements = await response.Content.ReadFromJsonAsync<AssetStatement[]>(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (actual.Count == 0 || statements?.Any(statement =>
            statement.Relation?.Contains("delegate_permission/common.handle_all_urls") == true
            && statement.Target?.Namespace == "android_app" && statement.Target.PackageName == PackageName
            && statement.Target.Fingerprints?.Any(fingerprint => actual.Contains(fingerprint.Replace(":", string.Empty))) == true) != true)
        {
            throw new InvalidDataException();
        }
    }

    private static ServerConfiguration Normalize(Uri origin) => ServerAddress.TryNormalize(origin.AbsoluteUri, out var configuration)
        ? configuration : throw new InvalidDataException();

    private static async Task<SessionDto> WaitForApprovalAsync(Uri origin, PairingRecoveryRecord claim, CancellationToken cancellationToken)
    {
        var interval = Math.Clamp(claim.Interval, 2, 10);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            var result = await PostAsync<DevicePollDto>(origin, "poll", new { deviceCode = claim.DeviceCode }, cancellationToken).ConfigureAwait(false);
            if (result.Status == "approved" && result.Session is { } session)
            {
                return session;
            }

            // The server keeps approved responses replayable for 300 seconds so a
            // lost response can be recovered. consumed means that window ended;
            // the session cannot be recreated without a fresh user pairing.
            if (result.Status is "expired" or "consumed")
            {
                throw new PairingExpiredException();
            }

            if (result.Status == "slow_down")
            {
                interval = Math.Min(interval + 2, 10);
            }
            else if (result.Status != "pending")
            {
                throw new InvalidDataException();
            }
        }
    }

    private async Task SaveSessionAsync(ServerConfiguration configuration, SessionDto session, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (session.User?.Id is not { Length: > 0 } id || session.AccessToken is not { Length: > 0 } access
            || session.RefreshToken is not { Length: > 0 } refresh || session.AccessTokenExpiresAt is not { } accessExpiry
            || session.RefreshTokenExpiresAt is not { } refreshExpiry || accessExpiry <= now || refreshExpiry <= now)
        {
            throw new InvalidDataException();
        }

        var context = ApplicationContext ?? this;
        var config = new AndroidServerConfigProvider(context);
        var tokens = new TokenStore(new AndroidSecretStorage(context));
        var previous = await tokens.LoadSessionAsync(configuration.NormalizedOrigin, cancellationToken).ConfigureAwait(false);
        var previousConfig = await config.GetAsync(cancellationToken).ConfigureAwait(false);
        var device = await tokens.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        if (!config.Save(configuration))
        {
            throw new IOException("无法保存服务器配置，原账号未更改。");
        }

        try
        {
            await tokens.SaveSessionAsync(new StoredSession
            {
                ServerOrigin = configuration.NormalizedOrigin, UserId = id, AccessToken = access, RefreshToken = refresh,
                AccessTokenExpiresAt = accessExpiry, RefreshTokenExpiresAt = refreshExpiry, DeviceId = device,
                DeviceLabel = configuration.DeviceLabel,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            if (previous is not null)
            {
                await tokens.SaveSessionAsync(previous, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await tokens.DeleteSessionAsync(configuration.NormalizedOrigin, CancellationToken.None).ConfigureAwait(false);
            }

            if (previousConfig is not null)
            {
                config.Save(previousConfig);
            }
            throw;
        }
    }

    private static void ValidateClaim(Claim claim)
    {
        if (claim.DeviceCode is not { Length: 43 } || claim.ShortCode is not { Length: 6 } || claim.ExpiresIn is < 1 or > 300)
        {
            throw new InvalidDataException();
        }
    }

    private static async Task<T> PostAsync<T>(Uri origin, string action, object body, CancellationToken cancellationToken)
    {
        using var response = await Http.PostAsJsonAsync(new Uri(origin, "/v1/mobile/pairing/" + action), body, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new PairingExpiredException();
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken).ConfigureAwait(false) ?? throw new InvalidDataException();
    }

    private sealed record AssetStatement(string[]? Relation, AssetTarget? Target);
    private sealed record AssetTarget(string? Namespace,
        [property: System.Text.Json.Serialization.JsonPropertyName("package_name")] string? PackageName,
        [property: System.Text.Json.Serialization.JsonPropertyName("sha256_cert_fingerprints")] string[]? Fingerprints);
    private sealed record Claim(string? DeviceCode, string? ShortCode, long ExpiresIn, int Interval, string? ClaimSha256);
    private sealed class PairingExpiredException : Exception;
}
