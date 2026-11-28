using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mosaic.Server.Tests;

public sealed class SyncV2Tests
{
    private static object TaskPayload(Guid id, string title = "任务", long revision = 1, bool isCompleted = false) => new
    {
        id = id.ToString(), title, notes = "", isCompleted,
        createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = isCompleted ? "2026-01-01T02:00:00Z" : "2026-01-01T00:00:00Z",
        revision, completedAtUtc = isCompleted ? "2026-01-01T02:00:00Z" : null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        attachments = Array.Empty<object>(),
    };

    [Fact]
    public async Task Flat_v2_command_is_atomic_and_permanently_idempotent()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-command@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        var key = "task." + id;
        var command = Command(key, "00000000000040008000000000000001", 0, TaskPayload(id));
        var first = await server.PostAsync("/v1/sync/changes", command, token);
        Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal("applied", firstBody.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("1", firstBody.RootElement.GetProperty("cursor").GetString());
        Assert.Equal(1, firstBody.RootElement.GetProperty("changes").GetArrayLength());
        Assert.Equal("00000000000040008000000000000001", firstBody.RootElement.GetProperty("receipt").GetProperty("operationId").GetString());

        var repeat = await server.PostAsync("/v1/sync/changes", command, token);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var replay = JsonDocument.Parse(await repeat.Content.ReadAsStringAsync());
        Assert.Equal(firstBody.RootElement.GetProperty("receipt").GetProperty("requestSha256").GetString(),
            replay.RootElement.GetProperty("receipt").GetProperty("requestSha256").GetString());
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_changes")));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_commands")));

        var query = await server.GetAsync("/v1/sync/commands/00000000000040008000000000000001", token);
        Assert.Equal(HttpStatusCode.OK, query.StatusCode);
        var legacy = await server.PostAsync("/v1/sync/changes", new { kind = "task", key = key, payload = TaskPayload(id) }, token);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
    }

    [Fact]
    public async Task Source_operation_proof_is_device_bound_and_required()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-source@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        var first = Command("task." + id, "00000000000040008000000000000011", 0, TaskPayload(id));
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", first, token)).StatusCode);
        var proof = new { sourceOperation = "00000000000040008000000000000011" };
        var update = Command("task." + id, "00000000000040008000000000000012", 1, TaskPayload(id, "更新", 2), proof, clientRevision: 2);
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", update, token)).StatusCode);
        var secondId = Guid.NewGuid();
        var stolen = Command("task." + secondId, "00000000000040008000000000000013", 0, TaskPayload(secondId), new { sourceOperation = "00000000000040008000000000000011" });
        var stolenResponse = await server.PostAsync("/v1/sync/changes", stolen, token);
        Assert.Equal(HttpStatusCode.Conflict, stolenResponse.StatusCode);
    }

    [Fact]
    public async Task Snapshot_matches_flat_cursor_and_provides_device_read_proof()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-snapshot@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", Command("task." + id, "00000000000040008000000000000021", 0, TaskPayload(id)), token)).StatusCode);
        var created = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.Equal(1, body.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal("1", body.RootElement.GetProperty("cursor").GetString());
        var snapshotId = body.RootElement.GetProperty("snapshotId").GetString();
        var update = Command("task." + id, "00000000000040008000000000000022", 1, TaskPayload(id, "更新", 2),
            new { snapshotId, itemServerRevision = 1 }, clientRevision: 2);
        var edit = await server.PostAsync("/v1/sync/changes", update, token);
        Assert.True(edit.StatusCode == HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        var pull = await server.GetAsync("/v1/sync/pull?deviceId=desktop-a&cursor=0", token);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        using var page = JsonDocument.Parse(await pull.Content.ReadAsStringAsync());
        Assert.Equal("2", page.RootElement.GetProperty("nextCursor").GetString());
    }

    [Fact]
    public async Task Legacy_put_only_archives_evidence_without_authoritative_data()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-legacy@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var result = await server.PutAsync("/v1/backups", new
        {
            deviceId = "desktop-old", items = new[] { new { kind = "task", key = "task.old", revision = 1L, payload = new { title = "旧包" } } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        using var body = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.Equal("backup.legacy_write_unsupported", body.RootElement.GetProperty("code").GetString());
        Assert.True(body.RootElement.GetProperty("details").GetProperty("archived").GetBoolean());
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM legacy_backup_archives")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM backups")));
    }

    [Fact]
    public async Task V2_schema_upgrades_existing_v1_install_in_one_migration()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-v2", Guid.NewGuid() + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = Mosaic.Server.Data.Schema.Migration1 + Mosaic.Server.Data.Schema.Migration2 + Mosaic.Server.Data.Schema.Migration3 + Mosaic.Server.Data.Schema.Migration4;
            await command.ExecuteNonQueryAsync();
            command.CommandText = "CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY,name TEXT NOT NULL,applied_at INTEGER NOT NULL,sha256 TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "INSERT INTO schema_migrations(version,name,applied_at,sha256) VALUES(1,'initial',0,''),(2,'sessions',0,''),(3,'attachments',0,''),(4,'pairing',0,'');";
            await command.ExecuteNonQueryAsync();
        }
        var database = new Mosaic.Server.Data.Database(path);
        await new Mosaic.Server.Data.DatabaseMigrator(database, TimeProvider.System).ApplyAsync();
        await using var verify = new SqliteConnection("Data Source=" + path);
        await verify.OpenAsync();
        var scalar = verify.CreateCommand();
        scalar.CommandText = "SELECT MAX(version) FROM schema_migrations";
        Assert.Equal(5L, await scalar.ExecuteScalarAsync());
        await scalar.DisposeAsync(); await verify.DisposeAsync(); SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    [Fact]
    public async Task Cross_device_flow_converges_after_snapshot_rebuild()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-cross-device@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        var key = id.ToString("D");

        var desktopCreate = Command(key, "00000000000040008000000000000031", 0, TaskPayload(id), deviceId: "desktop-a");
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", desktopCreate, token)).StatusCode);

        var snapshot = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "mobile-m" }, token);
        using var snapshotBody = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        var snapshotId = snapshotBody.RootElement.GetProperty("snapshotId").GetString();

        var mobileComplete = Command(key, "00000000000040008000000000000032", 1,
            TaskPayload(id, "手机完成", 2, isCompleted: true),
            new { snapshotId, itemServerRevision = 1 }, clientRevision: 2, deviceId: "mobile-m");
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", mobileComplete, token)).StatusCode);

        var pulls = await server.GetAsync("/v1/sync/pull?deviceId=desktop-a&cursor=0", token);
        using var page = JsonDocument.Parse(await pulls.Content.ReadAsStringAsync());
        var mobileChange = page.RootElement.GetProperty("changes").EnumerateArray()
            .Last(item => item.GetProperty("key").GetString() == key && item.GetProperty("serverRevision").GetInt64() == 2);
        Assert.True(mobileChange.GetProperty("payload").GetProperty("isCompleted").GetBoolean());

        var desktopSnapshotResponse = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        using var desktopSnapshot = JsonDocument.Parse(await desktopSnapshotResponse.Content.ReadAsStringAsync());
        var desktopSnapshotId = desktopSnapshot.RootElement.GetProperty("snapshotId").GetString();
        var desktopDelete = Command(key, "00000000000040008000000000000033", 2, null,
            new { snapshotId = desktopSnapshotId, itemServerRevision = 2 }, deleted: true, clientRevision: 3, deviceId: "desktop-a");
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", desktopDelete, token)).StatusCode);

        var rebuilt = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-b" }, token);
        using var rebuiltBody = JsonDocument.Parse(await rebuilt.Content.ReadAsStringAsync());
        var item = rebuiltBody.RootElement.GetProperty("items").EnumerateArray()
            .Single(entry => entry.GetProperty("key").GetString() == key);
        Assert.True(item.GetProperty("deleted").GetBoolean());
        Assert.Equal(3, item.GetProperty("serverRevision").GetInt64());
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items WHERE kind='task' AND deleted=0")));

        var legacy = await server.PutAsync("/v1/backups", new
        {
            deviceId = "desktop-old",
            items = new[] { new { kind = "task", key, revision = 1L, payload = TaskPayload(id) } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        using var rebuiltAfterLegacy = JsonDocument.Parse(await (await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-b" }, token)).Content.ReadAsStringAsync());
        Assert.True(rebuiltAfterLegacy.RootElement.GetProperty("items").EnumerateArray()
            .Single(entry => entry.GetProperty("key").GetString() == key).GetProperty("deleted").GetBoolean());
    }

    private static object Command(
        string key,
        string operationId,
        long baseRevision,
        object? payload = null,
        object? baseProof = null,
        bool deleted = false,
        long clientRevision = 1,
        object[]? attachments = null,
        string deviceId = "desktop-a") => new
    {
        protocol = 2,
        deviceId,
        kind = "task",
        key,
        payload = deleted ? null : payload,
        deleted,
        baseServerRevision = baseRevision,
        clientRevision,
        clientOperationId = operationId,
        idempotencyKey = operationId,
        baseProof,
        attachments = attachments ?? Array.Empty<object>(),
    };

    private static async Task<object> ScalarAsync(TestServerHost server, string text)
    {
        await using var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await connection.OpenAsync();
        var command = connection.CreateCommand(); command.CommandText = text;
        return await command.ExecuteScalarAsync() ?? 0L;
    }
}
