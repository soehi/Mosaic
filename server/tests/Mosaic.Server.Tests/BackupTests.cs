using System.Net;

namespace Mosaic.Server.Tests;

public sealed class BackupTests
{
    private static object TwoItemBackup(string deviceId = "device-1") => new
    {
        deviceId,
        items = new object[]
        {
            new { kind = "task", key = "task-1", revision = 3, payload = new { title = "写周报", done = false } },
            new { kind = "setting", key = "appearance.theme", revision = 1, payload = new { mode = "dark" } },
        },
    };

    [Fact]
    public async Task Legacy_backup_write_is_always_quarantined()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        foreach (var body in new object[]
        {
            new { deviceId = "device-1", items = new object[] { new { kind = "task", key = "same", revision = 1, payload = new { a = 1 } }, new { kind = "task", key = "same", revision = 2, payload = new { a = 2 } } } },
            new { deviceId = "device-1", items = new[] { new { kind = "note", key = "k", revision = 1, payload = new { a = 1 } } } },
        })
        {
            var response = await host.PutAsync("/v1/backups", body, token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        var valid = await host.PutAsync("/v1/backups", new { deviceId = "device-1", items = new[] { new { kind = "task", key = "k", revision = 1, payload = new { a = 1 } } } }, token);
        Assert.Equal(HttpStatusCode.Conflict, valid.StatusCode);
        var missingDevice = await host.PutAsync("/v1/backups", new { items = new[] { new { kind = "task", key = "k", revision = 1, payload = new { a = 1 } } } }, token);
        Assert.Equal(HttpStatusCode.BadRequest, missingDevice.StatusCode);
    }

}
