using System.Net;
using System.Text.Json;

namespace Mosaic.Server.Tests;

public sealed class SyncTests
{
    private static object Push(
        string key,
        long baseRevision,
        object? payload = null,
        string kind = "task",
        string? idempotencyKey = null,
        bool deleted = false,
        string deviceId = "device-1") => new
    {
        deviceId,
        kind,
        key,
        payload = deleted ? null : payload ?? new { title = key },
        deleted,
        baseServerRevision = baseRevision,
        clientRevision = 1,
        idempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString("N"),
    };

    private static async Task<JsonElement> PushAsync(TestServerHost host, string token, object body)
    {
        var response = await host.PostAsync("/v1/sync/changes", body, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await TestServerHost.JsonAsync(response);
    }

    [Fact]
    public async Task Legacy_change_write_is_rejected_and_read_remains_compatible()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var rejected = await host.PostAsync("/v1/sync/changes", Push("task-1", 0, new { title = "A" }), token);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/sync/pull?deviceId=device-1&cursor=0&limit=100");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var pull = await TestServerHost.JsonAsync(response);
        Assert.Equal(0, pull.GetProperty("changes").GetArrayLength());
        Assert.Equal(0, long.Parse(pull.GetProperty("nextCursor").GetString()!));
    }

    [Fact]
    public async Task Capabilities_no_longer_advertise_task_versions()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var capabilities = await TestServerHost.JsonAsync(await host.GetAsync("/v1/sync/capabilities", token));
        var features = capabilities.GetProperty("features").EnumerateArray().Select(feature => feature.GetString()!).ToArray();
        Assert.DoesNotContain("taskVersions", features);
        Assert.Contains("stream", features);
    }

}
