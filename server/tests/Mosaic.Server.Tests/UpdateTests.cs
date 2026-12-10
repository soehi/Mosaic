using System.Net;
using System.Text.Json;

namespace Mosaic.Server.Tests;

public sealed class UpdateTests
{
    [Fact]
    public async Task Latest_update_is_public_and_reports_only_version_numbers()
    {
        await using var host = await TestServerHost.StartAsync(options =>
            options.ClientReleaseManifest = WriteManifest(
                options,
                new { desktop = new { version = "0.19.32" }, android = new { version = "0.5.0", versionCode = 28 } }));

        // No Authorization header at all: the endpoint must not require a session.
        using var response = await host.GetAsync("/v1/updates/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoCache);

        var body = await TestServerHost.JsonAsync(response);
        Assert.Equal(2, body.EnumerateObject().Count());

        var desktop = body.GetProperty("desktop");
        Assert.Single(desktop.EnumerateObject());
        Assert.Equal("0.19.32", desktop.GetProperty("version").GetString());

        var android = body.GetProperty("android");
        Assert.Equal(2, android.EnumerateObject().Count());
        Assert.Equal("0.5.0", android.GetProperty("version").GetString());
        Assert.Equal(28, android.GetProperty("versionCode").GetInt32());
    }

    [Fact]
    public async Task Latest_update_returns_404_and_warns_at_startup_when_the_manifest_is_missing()
    {
        await using var host = await TestServerHost.StartAsync(options =>
            options.ClientReleaseManifest = Path.Combine(options.DataDirectory, "absent-client-release.json"));

        using var response = await host.GetAsync("/v1/updates/latest");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(host.Logs.Messages, line =>
            line.Contains("客户端发布清单缺失或无效", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Latest_update_returns_404_for_an_invalid_version()
    {
        await using var host = await TestServerHost.StartAsync(options =>
            options.ClientReleaseManifest = WriteManifest(
                options,
                new { desktop = new { version = "1.2" }, android = new { version = "0.5.0", versionCode = 28 } }));

        using var response = await host.GetAsync("/v1/updates/latest");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Latest_update_returns_404_for_an_invalid_version_code()
    {
        await using var host = await TestServerHost.StartAsync(options =>
            options.ClientReleaseManifest = WriteManifest(
                options,
                new { desktop = new { version = "0.19.32" }, android = new { version = "0.5.0", versionCode = 0 } }));

        using var response = await host.GetAsync("/v1/updates/latest");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Latest_update_returns_404_for_malformed_json()
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            var path = Path.Combine(options.DataDirectory, "client-release.json");
            File.WriteAllText(path, "{ not json");
            options.ClientReleaseManifest = path;
        });

        using var response = await host.GetAsync("/v1/updates/latest");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static string WriteManifest(ServerOptions options, object manifest)
    {
        var path = Path.Combine(options.DataDirectory, "client-release.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        return path;
    }
}
