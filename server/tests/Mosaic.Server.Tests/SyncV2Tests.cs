using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Mosaic.Server.Tests;

public sealed class SyncV2Tests
{
    private static object Command(
        string key,
        string operationId,
        long baseRevision,
        object? payload = null,
        object? baseProof = null,
        bool deleted = false,
        long clientRevision = 1) => new
    {
        operationId,
        kind = "task",
        key,
        payload = deleted ? null : payload,
        deleted,
        baseServerRevision = baseRevision,
        clientRevision,
        schemaVersion = "2.0",
        baseProof,
        attachments = Array.Empty<object>(),
    };

    private static object TaskPayload(Guid id, string title = "任务", long revision = 1) => new
    {
        id = id.ToString(), title, notes = "", isCompleted = false,
        createdAtUtc = "2025-01-01T00:00:00.0000000Z", updatedAtUtc = "2025-01-01T00:00:00.0000000Z",
        revision, completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        attachments = Array.Empty<object>(),
    };

    [Fact]
    public async Task V2_command_is_strict_atomic_and_permanently_idempotent()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-command@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        var key = "task." + id;
        var command = Command(key, "00000000-0000-4000-8000-000000000001", 0, TaskPayload(id));
        using var first = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new { deviceId = "desktop-a", protocol = 2, command }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal("Committed", firstBody.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(1, firstBody.RootElement.GetProperty("receipt").GetProperty("serverRevision").GetInt64());

        using var repeat = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new { deviceId = "desktop-a", protocol = 2, command }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var receipt = await GetAsync(server.Client, "/v1/sync/receipts/" + "00000000-0000-4000-8000-000000000001", new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_changes")));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_commands")));
        using var legacy = await PostAsJsonAsync(server.Client, "/v1/sync/changes", new { }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
    }

    [Fact]
    public async Task V2_source_operation_belongs_to_device_and_schema_is_required()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-source@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var firstId = Guid.NewGuid(); var secondId = Guid.NewGuid();
        var first = Command("task." + firstId, "00000000-0000-4000-8000-000000000011", 0, TaskPayload(firstId));
        using var committed = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new { deviceId = "desktop-a", protocol = 2, command = first }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.True(committed.StatusCode == HttpStatusCode.OK, await committed.Content.ReadAsStringAsync());
        var proof = new { sourceKind = "task", sourceOperation = "00000000-0000-4000-8000-000000000011", sourceServerRevision = 1L, sourceItemKey = "task." + firstId };
        var second = Command("task." + secondId, "00000000-0000-4000-8000-000000000012", 0, TaskPayload(secondId), proof);
        using var stolen = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new { deviceId = "desktop-b", protocol = 2, command = second }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.Conflict, stolen.StatusCode);
        var node = JsonNode.Parse(JsonSerializer.Serialize(second))!.AsObject();
        node.Remove("clientRevision");
        using var missing = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new { deviceId = "desktop-a", protocol = 2, command = node }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
    }

    [Fact]
    public async Task V2_snapshot_matches_cursor_items_and_device_read_proof()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-snapshot@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        using var command = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new
        {
            deviceId = "desktop-a", protocol = 2,
            command = Command("task." + id, "00000000-0000-4000-8000-000000000021", 0, TaskPayload(id)),
        }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.True(command.StatusCode == HttpStatusCode.OK, await command.Content.ReadAsStringAsync());
        using var created = await PostAsJsonAsync(server.Client, "/v1/sync/snapshots", new { deviceId = "desktop-a" }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var content = body.RootElement.GetProperty("content");
        Assert.Equal(1, content.GetProperty("cursor").GetInt64());
        Assert.Equal(1, content.GetProperty("items").GetArrayLength());
        var snapshotId = content.GetProperty("snapshotId").GetString();
        var proof = new { sourceKind = "task", sourceSnapshotId = snapshotId, sourceSnapshotSequence = 1L, sourceServerRevision = 1L, sourceItemKey = "task." + id };
        var updated = TaskPayload(id, "更新", 2);
        using var edit = await PostAsJsonAsync(server.Client, "/v1/sync/commands", new
        {
            deviceId = "desktop-a", protocol = 2,
            command = Command("task." + id, "00000000-0000-4000-8000-000000000022", 1, updated, proof, clientRevision: 2),
        }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        using var pull = await GetAsync(server.Client, "/v1/sync/pull?deviceId=desktop-a&cursor=0", new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        using var repeated = await GetAsync(server.Client, "/v1/sync/pull?deviceId=desktop-a&cursor=0", new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        using var latest = await GetAsync(server.Client, "/v1/backups/latest", new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.OK, latest.StatusCode);
    }

    [Fact]
    public async Task Legacy_put_only_archives_evidence_without_authoritative_data()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-legacy@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        using var result = await PutAsJsonAsync(server.Client, "/v1/backups", new
        {
            deviceId = "desktop-old", items = new[] { new { kind = "task", key = "task.old", revision = 1L, payload = new { title = "旧包" } } },
        }, new HttpRequestMessage() { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        using var body = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.Equal("legacy_snapshot_quarantined", body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("details").GetProperty("archiveId").GetString()));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM legacy_backup_archives")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM backups")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM backup_items")));
    }

    [Fact]
    public async Task V2_schema_upgrades_existing_v1_install_in_one_migration()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-v2", Guid.NewGuid() + ".db");
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = Mosaic.Server.Data.Schema.Migration1 + Mosaic.Server.Data.Schema.Migration2 + Mosaic.Server.Data.Schema.Migration3 + Mosaic.Server.Data.Schema.Migration4;
            await command.ExecuteNonQueryAsync();
            command.CommandText = "CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY,name TEXT NOT NULL,applied_at INTEGER NOT NULL,sha256 TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO schema_migrations(version,name,applied_at,sha256) VALUES(1,'initial',0,''),(2,'sessions',0,''),(3,'attachments',0,''),(4,'pairing',0,'');";
            await command.ExecuteNonQueryAsync();
        }
        var options = new ServerOptions { DatabasePath = path, DataDirectory = Path.GetDirectoryName(path)! };
        var database = new Mosaic.Server.Data.Database(path);
        await new Mosaic.Server.Data.DatabaseMigrator(database, TimeProvider.System).ApplyAsync();
        await using var verify = new SqliteConnection("Data Source=" + path);
        await verify.OpenAsync();
        var scalar = verify.CreateCommand();
        scalar.CommandText = "SELECT MAX(version) FROM schema_migrations";
        Assert.Equal(5L, await scalar.ExecuteScalarAsync());
        await scalar.DisposeAsync();
        await verify.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    private static HttpRequestMessage Request(string method, string path, object body, string token)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }
    private static Task<HttpResponseMessage> PostAsJsonAsync(HttpClient client, string path, object body, HttpRequestMessage token) => client.SendAsync(Request("POST", path, body, token.Headers.Authorization!.Parameter!));
    private static Task<HttpResponseMessage> PutAsJsonAsync(HttpClient client, string path, object body, HttpRequestMessage token) => client.SendAsync(Request("PUT", path, body, token.Headers.Authorization!.Parameter!));
    private static HttpRequestMessage Bearer(string token)
    {
        var request = new HttpRequestMessage();
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }
    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string path, HttpRequestMessage bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = bearer.Headers.Authorization;
        return client.SendAsync(request);
    }
    private static async Task<object> ScalarAsync(TestServerHost server, string text)
    {
        await using var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = text;
        return await command.ExecuteScalarAsync() ?? 0L;
    }
}
