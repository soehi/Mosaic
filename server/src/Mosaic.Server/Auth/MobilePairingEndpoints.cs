using Mosaic.Server.Http;
using Mosaic.Server.Security;

namespace Mosaic.Server.Auth;

internal static class MobilePairingEndpoints
{
    public static void MapMobilePairing(this WebApplication app, MobileRelease? release)
    {
        var group = app.MapGroup("/v1/mobile/pairing");
        group.AddEndpointFilter(async (context, next) =>
        {
            if (release is null)
            {
                throw new ApiException(503, "mobile.unavailable", "服务器的手机组件安装包或发布清单尚未就绪。");
            }
            if (!context.HttpContext.Request.IsHttps)
            {
                throw new ApiException(503, "mobile.https_required", "手机组件配对要求 HTTPS 请求。");
            }

            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        group.MapPost("/start", async (HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SessionService sessions, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
        {
            MobilePairingStartRequest? body = null;
            if (http.Request.ContentLength is > 0 ||
                http.Request.ContentLength is null && http.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
                body = await http.Request.ReadFromJsonAsync<MobilePairingStartRequest>(ct);
            var principal = await AuthSupport.RequirePrincipalAsync(http, sessions);
            var reference = await flow.StartAsync(principal, body?.RequestKey, ct);
            return Results.Json(new { reference, url = new Uri(release!.Origin, "/device/mobile/connect#" + reference).AbsoluteUri });
        });
        group.MapPost("/status", async (ReferenceRequest body, HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SessionService sessions, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
            Results.Json(await flow.StatusAsync(await AuthSupport.RequirePrincipalAsync(http, sessions), body.Reference, ct)));
        group.MapPost("/approve", async (ApproveRequest body, HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SessionService sessions, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
        {
            await flow.ApproveAsync(await AuthSupport.RequirePrincipalAsync(http, sessions), body.Reference, body.ShortCode, ct);
            return Results.NoContent();
        });
        group.MapPost("/cancel", async (ReferenceRequest body, HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SessionService sessions, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
        {
            await flow.CancelAsync(await AuthSupport.RequirePrincipalAsync(http, sessions), body.Reference, ct);
            return Results.NoContent();
        });
        group.MapPost("/claim", async (ClaimRequest body, HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SecretHasher hasher, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
            Results.Json(await flow.ClaimAsync(body.Reference, body.DeviceLabel, body.AppVersion, AuthSupport.IpHash(http, hasher), ct)));
        group.MapPost("/poll", async (DevicePollRequest body, HttpContext http, [Microsoft.AspNetCore.Mvc.FromServices] SecretHasher hasher, [Microsoft.AspNetCore.Mvc.FromServices] MobilePairingService flow, CancellationToken ct) =>
        {
            var result = await flow.PollAsync(body.DeviceCode, AuthSupport.IpHash(http, hasher), ct);
            return Results.Json(new
            {
                result.Status,
                result.Interval,
                session = result.Session is { } session ? AuthSupport.SessionJson(session) : null,
            });
        });

        // Read-only public manifest for the landing page: no authentication and
        // no filesystem paths. It disappears together with the rest of the
        // mobile component when no valid release has been loaded.
        app.MapGet("/device/release.json", (HttpContext http) =>
        {
            if (release is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "no-cache";
            return Results.Json(new
            {
                package = MobileRelease.PackageName,
                apk = release.ApkFileName,
                sha256 = release.Sha256,
                certificateSha256 = release.CertificateSha256.Replace(":", string.Empty, StringComparison.Ordinal),
            });
        });

        if (release is null)
        {
            return;
        }

        app.MapGet("/device/mobile", (HttpContext http) => http.Request.IsHttps
            ? Results.Content(LandingPage, "text/html; charset=utf-8") : Results.NotFound());
        app.MapGet("/device/mobile/connect", (HttpContext http) => http.Request.IsHttps
            ? Results.Content(LandingPage, "text/html; charset=utf-8") : Results.NotFound());
        app.MapGet("/device/mobile.apk", (HttpContext http) => http.Request.IsHttps
            ? Results.File(release.ApkPath, "application/vnd.android.package-archive", "mosaic-mobile.apk", enableRangeProcessing: true)
            : Results.NotFound());
        app.MapGet("/.well-known/assetlinks.json", (HttpContext http) => http.Request.IsHttps
            ? Results.Json(new[]
            {
                new
                {
                    relation = new[] { "delegate_permission/common.handle_all_urls" },
                    target = new
                    {
                        @namespace = "android_app",
                        package_name = MobileRelease.PackageName,
                        sha256_cert_fingerprints = new[] { release.CertificateSha256 },
                    },
                },
            }) : Results.NotFound());
    }

    private sealed record MobilePairingStartRequest(string? RequestKey);
    private sealed record ReferenceRequest(string? Reference);
    private sealed record ApproveRequest(string? Reference, string? ShortCode);
    private sealed record ClaimRequest(string? Reference, string? DeviceLabel, string? AppVersion);

    private const string LandingPage = """
        <!doctype html>
        <html lang="zh-CN">
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>下载 Mosaic 手机组件</title>
        <style>
          body{font:16px/1.6 system-ui,sans-serif;background:#fff8ee;color:#2b201c;margin:0;padding:24px}
          main{max-width:28rem;margin:8vh auto;padding:32px;border-radius:24px;background:linear-gradient(#ffca57,#f4a06d)}
          h1{font-size:1.65rem;line-height:1.2;margin:0 0 1rem} a{color:#332017}
          p{margin:.85rem 0}
          .button{display:block;padding:.8rem 1rem;border-radius:12px;background:#2b201c;color:#fff8ee;font-weight:600;text-align:center;text-decoration:none}
          .button.secondary{background:#fff8ee;color:#2b201c}
          .hint{font-size:.92rem;opacity:.82}
        </style>
        <main>
          <h1>Mosaic 手机组件</h1>
          <p>安装 APK 后，点「打开组件」或重新扫描桌面二维码。核对手机与桌面的配对码，再在桌面批准。</p>
          <p><a class="button" href="/device/mobile.apk">下载 Android APK</a></p>
          <p><a id="connect" class="button secondary" href="/device/mobile/connect" hidden>打开组件</a></p>
          <p id="tip" class="hint" hidden></p>
        </main>
        <script>
          (function () {
            var reference = location.hash.slice(1);
            if (!/^[A-Za-z0-9_-]{43}$/.test(reference)) return;
            var target = '/device/mobile/connect#' + reference;
            var link = document.getElementById('connect');
            var tip = document.getElementById('tip');
            link.href = target;
            link.hidden = false;
            // The hash is never removed: after installing the APK the user can
            // return to this page, tap the button, or scan the QR code again.
            // Keep the button as a normal anchor navigation; Chrome only hands
            // verified App Links to the app on user-gesture link clicks.
            // The timed location.replace below is only a best-effort fallback.

            var key = 'mosaic.pairing.' + reference;
            function remember() { try { sessionStorage.setItem(key, '1'); return true; } catch (e) { return false; } }
            function tried() { try { return sessionStorage.getItem(key) === '1'; } catch (e) { return null; } }

            // Only Android can handle the App Link. Try at most once per
            // reference so an uninstalled phone cannot be sent into a reload loop.
            if (!/Android/i.test(navigator.userAgent)) return;
            var alreadyTried = tried();
            if (alreadyTried === null) {
              tip.textContent = '已安装 Mosaic？请点「打开组件」；若未安装，请先下载 APK，安装后再点「打开组件」或再次扫码。';
              tip.hidden = false;
              return;
            }
            if (alreadyTried) {
              tip.textContent = '刚才已尝试打开 Mosaic；若没有反应，说明尚未安装，请先下载 APK，安装后点「打开组件」或再次扫码。';
              tip.hidden = false;
              return;
            }
            if (!remember()) {
              tip.textContent = '已安装 Mosaic？请点「打开组件」；若未安装，请先下载 APK，安装后再点「打开组件」或再次扫码。';
              tip.hidden = false;
              return;
            }
            tip.textContent = '已安装 Mosaic？正在尝试打开手机组件；若未安装，请先下载 APK。';
            tip.hidden = false;
            var timer = setTimeout(function () {
              if (document.visibilityState === 'visible') location.replace('/device/mobile/connect#' + reference);
            }, 1500);
            function cancel() { clearTimeout(timer); }
            // Any tap (for example the download button) cancels the automatic
            // attempt so the download page is not navigated away from.
            document.addEventListener('pointerdown', cancel, { once: true, passive: true });
            document.addEventListener('keydown', cancel, { once: true });
          })();
        </script>
        </html>
        """;
}
