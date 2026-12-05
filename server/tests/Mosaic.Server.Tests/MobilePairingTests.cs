using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Mosaic.Mobile.Wire;

namespace Mosaic.Server.Tests;

public sealed class MobilePairingTests
{
    [Fact]
    public async Task Lost_start_response_retries_to_the_same_reference()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        var (_, _, desktop) = await host.RegisterAsync();
        var access = TestServerHost.AccessToken(desktop);
        var request = new { requestKey = new string('K', 64) };
        var first = await TestServerHost.JsonAsync(await host.PostAsync(Pair("start"), request, access));
        var second = await TestServerHost.JsonAsync(await host.PostAsync(Pair("start"), request, access));
        Assert.Equal(first.GetProperty("reference").GetString(), second.GetProperty("reference").GetString());
    }

    [Fact]
    public async Task Pairing_requires_the_original_desktop_family_then_replays_the_same_session_during_recovery()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        var (email, password, desktop) = await host.RegisterAsync();
        var (_, _, anotherUser) = await host.RegisterAsync();
        var anotherDevice = await TestServerHost.JsonAsync(await host.PostAsync("/v1/auth/login", new { email, password }));
        var access = TestServerHost.AccessToken(desktop);
        var tasks = Enumerable.Range(1, 5).Select(index => Guid.NewGuid().ToString("D")).ToArray();
        var taskPayloads = tasks.Take(4).Select((key, index) => new
        {
            id = key,
            title = $"验收任务 {index + 1}",
            notes = "", isCompleted = false,
            createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z",
            revision = 1, completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments = Array.Empty<object>(),
        }).ToArray();
        using var legacy = await host.PutAsync("/v1/backups", new
        {
            deviceId = "desktop-test",
            items = tasks.Take(4).Select((key, index) => new { kind = "task", key, revision = 1, payload = new { title = $"验收任务 {index + 1}" } }),
        }, access);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        for (var index = 0; index < taskPayloads.Length; index++)
        {
            using var seed = await host.PostAsync("/v1/sync/changes", new
            {
                protocol = 2, deviceId = "desktop-test", kind = "task", key = "task." + tasks[index],
                payload = taskPayloads[index], deleted = false, baseServerRevision = 0, clientRevision = 1,
                clientOperationId = $"0000000000004000800000000000000{index + 1}",
                idempotencyKey = $"0000000000004000800000000000000{index + 1}",
                attachments = Array.Empty<object>(),
            }, access);
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        }
        using var upload = await host.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-test" }, access);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var backup = await TestServerHost.JsonAsync(upload);
        using var push = await host.PostAsync("/v1/sync/changes", new
        {
            protocol = 2, deviceId = "desktop-test", kind = "task", key = "task." + tasks[4],
            payload = new
            {
                id = tasks[4], title = "增量任务", notes = "", isCompleted = false,
                createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z",
                revision = 1, completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
                attachments = Array.Empty<object>(),
            },
            deleted = false, baseServerRevision = 0, clientRevision = 1,
            clientOperationId = "00000000000040008000000000000005", idempotencyKey = "00000000000040008000000000000005",
            attachments = Array.Empty<object>(),
        }, access);
        Assert.Equal(HttpStatusCode.OK, push.StatusCode);
        var reference = await StartAsync(host, access);
        using var landing = await host.GetAsync("/device/mobile/connect");
        using var apk = await host.GetAsync("/device/mobile.apk");
        using var association = await host.GetAsync("/.well-known/assetlinks.json");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        Assert.Equal("application/vnd.android.package-archive", apk.Content.Headers.ContentType?.MediaType);
        Assert.Contains("app.mosaic.tasks", await association.Content.ReadAsStringAsync());
        var waiting = await TestServerHost.JsonAsync(await host.PostAsync(Pair("status"), new { reference }, access));
        Assert.Equal("waiting", waiting.GetProperty("state").GetString());

        var (deviceCode, shortCode) = await ClaimAsync(host, reference);
        var pending = await TestServerHost.JsonAsync(await host.PostAsync(Pair("status"), new { reference }, access));
        Assert.Equal("pending", pending.GetProperty("state").GetString());
        Assert.Equal("Android Test", pending.GetProperty("deviceLabel").GetString());
        Assert.Equal("0.3.5", pending.GetProperty("appVersion").GetString());
        Assert.False(pending.TryGetProperty("shortCode", out _));
        var claimedAgain = await TestServerHost.JsonAsync(await host.PostAsync(Pair("claim"), new { reference }));
        Assert.Equal(deviceCode, claimedAgain.GetProperty("deviceCode").GetString());
        Assert.Equal(shortCode, claimedAgain.GetProperty("shortCode").GetString());
        using var wrongUser = await host.PostAsync(Pair("approve"), new { reference, shortCode }, TestServerHost.AccessToken(anotherUser));
        using var wrongDevice = await host.PostAsync(Pair("approve"), new { reference, shortCode }, TestServerHost.AccessToken(anotherDevice));
        using var wrongCode = await host.PostAsync(Pair("approve"), new { reference, shortCode = "wrong" }, access);
        Assert.Equal(HttpStatusCode.NotFound, wrongUser.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongDevice.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, wrongCode.StatusCode);
        using var approved = await host.PostAsync(Pair("approve"), new { reference, shortCode }, access);
        using var repeated = await host.PostAsync(Pair("approve"), new { reference, shortCode }, access);
        Assert.Equal(HttpStatusCode.NoContent, approved.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);

        var results = await Task.WhenAll(PollAsync(host, deviceCode), PollAsync(host, deviceCode));
        var mobile = results[0].GetProperty("session");
        Assert.All(results, result =>
        {
            var poll = Assert.IsType<DevicePollDto>(result.Deserialize<DevicePollDto>(WireJson.Options));
            Assert.Equal(DevicePollStatus.Approved, poll.Status);
            var session = Assert.IsType<SessionDto>(poll.Session);
            Assert.Equal(email, session.User?.Email);
            Assert.NotEmpty(session.User!.Id!);
            Assert.Equal(TestServerHost.AccessToken(mobile), session.AccessToken);
            Assert.Equal(TestServerHost.RefreshToken(mobile), session.RefreshToken);
            Assert.NotNull(session.AccessTokenExpiresAt);
            Assert.NotNull(session.RefreshTokenExpiresAt);
        });
        Assert.All(results, result => Assert.Equal(TestServerHost.RefreshToken(mobile), TestServerHost.RefreshToken(result.GetProperty("session"))));
        var recovered = await PollAsync(host, deviceCode);
        Assert.Equal(TestServerHost.RefreshToken(mobile), TestServerHost.RefreshToken(recovered.GetProperty("session")));
        Assert.Equal(email, mobile.GetProperty("user").GetProperty("email").GetString());
        var mobileAccess = TestServerHost.AccessToken(mobile);
        var latest = await TestServerHost.JsonAsync(await host.GetAsync("/v1/sync/snapshots/latest", mobileAccess));
        var snapshotId = latest.GetProperty("snapshotId").GetString();
        Assert.Equal(backup.GetProperty("snapshotId").GetString(), snapshotId);
        var snapshot = await TestServerHost.JsonAsync(await host.GetAsync($"/v1/sync/snapshots/{snapshotId}", mobileAccess));
        Assert.Equal(tasks.Take(4).Order(), snapshot.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("key").GetString()).Order());
        var cursor = latest.GetProperty("cursor").GetString();
        var changes = await TestServerHost.JsonAsync(await host.GetAsync($"/v1/sync/changes?after={cursor}&epoch=ready", mobileAccess));
        var change = Assert.Single(changes.GetProperty("changes").EnumerateArray());
        Assert.Equal(tasks[4], change.GetProperty("key").GetString());
        var log = string.Join('\n', host.Logs.Messages);
        Assert.DoesNotContain(reference, log, StringComparison.Ordinal);
        Assert.DoesNotContain(deviceCode, log, StringComparison.Ordinal);
        Assert.DoesNotContain(mobileAccess, log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claimed_pairing_expires_five_minutes_after_its_qr_was_created()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        var (_, _, desktop) = await host.RegisterAsync();
        var access = TestServerHost.AccessToken(desktop);
        var reference = await StartAsync(host, access);
        host.Clock.Advance(TimeSpan.FromMinutes(4));
        var (deviceCode, shortCode) = await ClaimAsync(host, reference);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        var status = await TestServerHost.JsonAsync(await host.PostAsync(Pair("status"), new { reference }, access));
        Assert.Equal("expired", status.GetProperty("state").GetString());
        using var repeatedClaim = await host.PostAsync(Pair("claim"), new { reference });
        Assert.Equal(HttpStatusCode.NotFound, repeatedClaim.StatusCode);
        using var approval = await host.PostAsync(Pair("approve"), new { reference, shortCode }, access);
        Assert.Equal(HttpStatusCode.Conflict, approval.StatusCode);
        var poll = await PollAsync(host, deviceCode);
        Assert.Equal("expired", poll.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, poll.GetProperty("session").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_or_signing_out_before_redemption_prevents_mobile_session(bool signOut)
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        var (_, _, desktop) = await host.RegisterAsync();
        var access = TestServerHost.AccessToken(desktop);
        var reference = await StartAsync(host, access);
        var (deviceCode, shortCode) = await ClaimAsync(host, reference);
        using var approval = await host.PostAsync(Pair("approve"), new { reference, shortCode }, access);
        Assert.Equal(HttpStatusCode.NoContent, approval.StatusCode);
        if (signOut)
        {
            using var logout = await host.PostAsync("/v1/auth/logout", new { refreshToken = TestServerHost.RefreshToken(desktop) }, access);
            Assert.True(logout.IsSuccessStatusCode);
        }
        else
        {
            using var cancel = await host.PostAsync(Pair("cancel"), new { reference }, access);
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        }
        var poll = await PollAsync(host, deviceCode);
        Assert.Equal("denied", poll.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, poll.GetProperty("session").ValueKind);
    }

    [Fact]
    public async Task Missing_release_disables_pairing_and_download()
    {
        await using var host = await TestServerHost.StartAsync(https: true);
        using var pairing = await host.PostAsync(Pair("start"));
        using var download = await host.GetAsync("/device/mobile.apk");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pairing.StatusCode);
        Assert.Equal("mobile.unavailable", (await TestServerHost.JsonAsync(pairing)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forwarded_https_enables_pairing_only_from_the_configured_proxy(bool trusted)
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            ConfigureRelease(options);
            options.TrustedProxies = [trusted ? "127.0.0.1" : "192.0.2.1"];
        });
        var (_, _, desktop) = await host.RegisterAsync();
        var access = TestServerHost.AccessToken(desktop);
        using var direct = await host.PostAsync(Pair("start"), token: access);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, direct.StatusCode);
        Assert.Equal("mobile.https_required", (await TestServerHost.JsonAsync(direct)).GetProperty("code").GetString());

        using var start = new HttpRequestMessage(HttpMethod.Post, Pair("start"));
        start.Headers.Authorization = new("Bearer", access);
        start.Headers.Add("X-Forwarded-For", "192.0.2.2");
        start.Headers.Add("X-Forwarded-Proto", "https");
        using var response = await host.Client.SendAsync(start);
        using var association = new HttpRequestMessage(HttpMethod.Get, "/.well-known/assetlinks.json");
        association.Headers.Add("X-Forwarded-For", "192.0.2.2");
        association.Headers.Add("X-Forwarded-Proto", "https");
        using var assetLinks = await host.Client.SendAsync(association);
        if (trusted)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.StartsWith("https://mosaic.test/device/mobile/connect#", (await TestServerHost.JsonAsync(response)).GetProperty("url").GetString());
            Assert.Equal(HttpStatusCode.OK, assetLinks.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("mobile.https_required", (await TestServerHost.JsonAsync(response)).GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.NotFound, assetLinks.StatusCode);
        }
    }

    [Fact]
    public async Task Landing_page_keeps_the_reference_and_offers_download_and_app_link()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        using var landing = await host.GetAsync("/device/mobile/connect");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        var html = await landing.Content.ReadAsStringAsync();
        Assert.Contains("location.hash.slice(1)", html, StringComparison.Ordinal);
        Assert.Contains("/^[A-Za-z0-9_-]{43}$/.test(reference)", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/device/mobile.apk\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"connect\"", html, StringComparison.Ordinal);
        Assert.Contains("link.href = target", html, StringComparison.Ordinal);
        Assert.Contains("location.replace('/device/mobile/connect#' + reference)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("preventDefault", html, StringComparison.Ordinal);
        Assert.DoesNotContain("history.replaceState", html, StringComparison.Ordinal);
        using var shortLanding = await host.GetAsync("/device/mobile");
        Assert.Equal(HttpStatusCode.OK, shortLanding.StatusCode);
        Assert.Equal(html, await shortLanding.Content.ReadAsStringAsync());
    }

    private static async Task<string> StartAsync(TestServerHost host, string access)
    {
        using var start = await host.PostAsync(Pair("start"), token: access);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var body = await TestServerHost.JsonAsync(start);
        var reference = body.GetProperty("reference").GetString()!;
        Assert.Equal("https://mosaic.test/device/mobile/connect#" + reference, body.GetProperty("url").GetString());
        return reference;
    }

    private static async Task<(string DeviceCode, string ShortCode)> ClaimAsync(TestServerHost host, string reference)
    {
        using var claim = await host.PostAsync(Pair("claim"), new MobilePairingClaimRequestDto(reference, "Android Test", "0.3.5"));
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var body = await TestServerHost.JsonAsync(claim);
        var result = Assert.IsType<MobilePairingClaimDto>(body.Deserialize<MobilePairingClaimDto>(WireJson.Options));
        Assert.Matches("^[A-Za-z0-9_-]{43}$", result.DeviceCode!);
        Assert.Matches("^[0-9]{6}$", result.ShortCode!);
        Assert.InRange(result.ExpiresIn, 1, 300);
        Assert.True(result.Interval > 0);
        return (result.DeviceCode!, result.ShortCode!);
    }

    private static async Task<JsonElement> PollAsync(TestServerHost host, string deviceCode)
    {
        using var response = await host.PostAsync(Pair("poll"), new { deviceCode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestServerHost.JsonAsync(response);
    }

    private static string Pair(string operation) => "/v1/mobile/pairing/" + operation;

    private static void ConfigureRelease(ServerOptions options)
    {
        var contents = "仅测试 HTTP 下载行为"u8.ToArray();
        File.WriteAllBytes(Path.Combine(options.DataDirectory, "test.apk"), contents);
        options.PublicUrl = "https://mosaic.test";
        options.MobileReleaseManifest = Path.Combine(options.DataDirectory, "mobile.json");
        File.WriteAllText(options.MobileReleaseManifest, JsonSerializer.Serialize(new
        {
            apk = "test.apk", package = "app.mosaic.tasks",
            sha256 = Convert.ToHexString(SHA256.HashData(contents)), certificateSha256 = new string('A', 64),
        }));
    }
}
