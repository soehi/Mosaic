using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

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

    private static object TaskPayload(Guid id, string title) => new
    {
        id = id.ToString(), title, notes = "", isCompleted = false,
        createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z",
        revision = 1, completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        attachments = Array.Empty<object>(),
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

    [Fact]
    public async Task Archives_and_snapshots_are_isolated_between_users()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, ownerSession) = await host.RegisterAsync("backup-owner@example.com", "ValidPass123!");
        var (_, _, otherSession) = await host.RegisterAsync("backup-other@example.com", "ValidPass123!");
        var owner = TestServerHost.AccessToken(ownerSession);
        var other = TestServerHost.AccessToken(otherSession);

        var taskId = Guid.NewGuid();
        var put = await host.PutAsync("/v1/backups", new
        {
            deviceId = "device-1",
            items = new[] { new { kind = "task", key = "task." + taskId, revision = 1, payload = TaskPayload(taskId, "隔离任务") } },
        }, owner);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;

        var ownerImport = await host.PostAsync($"/v1/sync/migrations/legacy-backups/{archiveId}/import", null, owner);
        Assert.Equal(HttpStatusCode.OK, ownerImport.StatusCode);
        var otherImport = await host.PostAsync($"/v1/sync/migrations/legacy-backups/{archiveId}/import", null, other);
        Assert.Equal(HttpStatusCode.NotFound, otherImport.StatusCode);

        var snapshot = await CreateSnapshotAsync(host, owner);
        var ownerRead = await host.GetAsync($"/v1/sync/snapshots/{snapshot.Id}", owner);
        Assert.Equal(HttpStatusCode.OK, ownerRead.StatusCode);
        Assert.Equal(1, snapshot.Body.GetProperty("items").GetArrayLength());

        var otherRead = await host.GetAsync($"/v1/sync/snapshots/{snapshot.Id}", other);
        Assert.Equal(HttpStatusCode.NotFound, otherRead.StatusCode);
        var otherLatest = await host.GetAsync("/v1/sync/snapshots/latest", other);
        Assert.Equal(HttpStatusCode.NotFound, otherLatest.StatusCode);

        // The archive is evidence only; a different account can never observe the task.
        var otherItem = await host.GetAsync("/v1/sync/items/task/task." + taskId, other);
        Assert.Equal(HttpStatusCode.NotFound, otherItem.StatusCode);
    }

    [Fact]
    public async Task Legacy_snapshot_read_verifies_content_and_allows_restore()
    {
        await using var host = await TestServerHost.StartAsync();
        var (email, _, session) = await host.RegisterAsync("backup-legacy@example.com", "ValidPass123!");
        var token = TestServerHost.AccessToken(session);

        const string payloadJson = "{\"done\":false,\"title\":\"写周报\"}";
        var content = "{\"items\":[{\"kind\":\"task\",\"key\":\"task-1\",\"revision\":1,\"payload\":" + payloadJson + "}]}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        await ExecuteAsync(host, """
            INSERT INTO backups(id,user_id,device_id,content_sha256,created_at,size_bytes,item_count,server_revision,sync_cursor)
            VALUES('legacy-valid',(SELECT id FROM users WHERE email=$email),'desktop-old',$hash,1700000000,$size,1,0,0);
            INSERT INTO backup_items(id,backup_id,kind,item_key,payload_json,revision)
            VALUES('legacy-valid-item','legacy-valid','task','task-1',$payload,1);
            """, ("$email", email), ("$hash", hash), ("$size", (long)Encoding.UTF8.GetByteCount(content)), ("$payload", payloadJson));

        var read = await host.GetAsync("/v1/backups/legacy-valid", token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var readBody = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(hash, readBody.RootElement.GetProperty("manifest").GetProperty("contentSha256").GetString());
        Assert.Equal("写周报", readBody.RootElement.GetProperty("items")[0].GetProperty("payload").GetProperty("title").GetString());

        var latest = await host.GetAsync("/v1/backups/latest", token);
        Assert.Equal(HttpStatusCode.OK, latest.StatusCode);
        using var latestBody = JsonDocument.Parse(await latest.Content.ReadAsStringAsync());
        Assert.Equal("legacy-valid", latestBody.RootElement.GetProperty("snapshotId").GetString());

        var restore = await host.PostAsync("/v1/backups/legacy-valid/restore", null, token);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        Assert.Equal(1L, await ScalarAsync(host, "SELECT COUNT(*) FROM settings_audit WHERE action='backup.restore:legacy-valid'"));

        await ExecuteAsync(host, "UPDATE backup_items SET payload_json=$payload WHERE id='legacy-valid-item'", ("$payload", """{"done":true,"title":"被篡改"}"""));
        var corruptRead = await host.GetAsync("/v1/backups/legacy-valid", token);
        Assert.Equal(HttpStatusCode.Conflict, corruptRead.StatusCode);
        Assert.Equal("backup.corrupt", await ErrorCodeAsync(corruptRead, HttpStatusCode.Conflict));
        var corruptRestore = await host.PostAsync("/v1/backups/legacy-valid/restore", null, token);
        Assert.Equal(HttpStatusCode.Conflict, corruptRestore.StatusCode);
        Assert.Equal("backup.corrupt", await ErrorCodeAsync(corruptRestore, HttpStatusCode.Conflict));
        Assert.Equal(1L, await ScalarAsync(host, "SELECT COUNT(*) FROM settings_audit WHERE action='backup.restore:legacy-valid'"));
    }

    [Fact]
    public async Task Corrupt_legacy_archive_is_rejected_on_import()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var put = await host.PutAsync("/v1/backups", TwoItemBackup(), token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;

        await ExecuteAsync(host, "UPDATE legacy_backup_archives SET body_json=body_json||' ' WHERE id=$id", ("$id", archiveId));
        var import = await host.PostAsync($"/v1/sync/migrations/legacy-backups/{archiveId}/import", null, token);
        Assert.Equal(HttpStatusCode.Conflict, import.StatusCode);
        Assert.Equal("backup.corrupt", await ErrorCodeAsync(import, HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Latest_never_returns_v2_snapshots_and_snapshot_is_restorable()
    {
        await using var host = await TestServerHost.StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var taskId = Guid.NewGuid();
        var operationId = Guid.NewGuid().ToString("N");
        var push = await host.PostAsync("/v1/sync/changes", new
        {
            protocol = 2, deviceId = "desktop-a", kind = "task", key = "task." + taskId,
            payload = TaskPayload(taskId, "可恢复任务"), deleted = false, baseServerRevision = 0,
            clientRevision = 1, clientOperationId = operationId, idempotencyKey = operationId,
            baseProof = (object?)null, attachments = Array.Empty<object>(),
        }, token);
        Assert.Equal(HttpStatusCode.OK, push.StatusCode);
        var snapshot = await CreateSnapshotAsync(host, token);

        // v2 snapshots must never leak into the legacy read endpoints.
        var legacyLatest = await host.GetAsync("/v1/backups/latest", token);
        Assert.Equal(HttpStatusCode.NotFound, legacyLatest.StatusCode);
        var legacyRead = await host.GetAsync("/v1/backups/" + snapshot.Id, token);
        Assert.Equal(HttpStatusCode.NotFound, legacyRead.StatusCode);

        // The v2 read carries everything a client needs to restore the task.
        var item = snapshot.Body.GetProperty("items")[0];
        Assert.Equal(taskId.ToString(), item.GetProperty("key").GetString());
        Assert.Equal(1L, item.GetProperty("revision").GetInt64());
        Assert.Equal(1L, item.GetProperty("serverRevision").GetInt64());
        Assert.Equal(0, item.GetProperty("attachments").GetArrayLength());
        Assert.Equal("可恢复任务", item.GetProperty("payload").GetProperty("title").GetString());
        Assert.Equal(0, snapshot.Body.GetProperty("pendingConflictCount").GetInt32());
    }

    [Fact]
    public async Task Archive_retention_and_per_user_quota_use_utf8_bytes()
    {
        await using var retained = await TestServerHost.StartAsync(options =>
        {
            options.BackupRetention = 2;
            options.BackupQuotaBytes = 1_000_000;
        });
        var (retainedEmail, _, retainedSession) = await retained.RegisterAsync();
        var retainedToken = TestServerHost.AccessToken(retainedSession);
        var ids = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            ids.Add(await PutArchiveAsync(retained, retainedToken, "task-" + index));
            retained.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(2L, await ScalarAsync(retained,
            "SELECT COUNT(*) FROM legacy_backup_archives WHERE user_id=(SELECT id FROM users WHERE email=$email)", ("$email", retainedEmail)));
        Assert.Equal(0L, await ScalarAsync(retained, "SELECT COUNT(*) FROM legacy_backup_archives WHERE id=$id", ("$id", ids[0])));
        Assert.Equal(1L, await ScalarAsync(retained, "SELECT COUNT(*) FROM legacy_backup_archives WHERE id=$id", ("$id", ids[2])));

        const long quota = 300;
        await using var small = await TestServerHost.StartAsync(options =>
        {
            options.BackupRetention = 10;
            options.BackupQuotaBytes = quota;
        });
        var (smallEmail, _, smallSession) = await small.RegisterAsync();
        var smallToken = TestServerHost.AccessToken(smallSession);
        for (var index = 0; index < 3; index++)
        {
            await PutArchiveAsync(small, smallToken, "quota-" + index);
            small.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var totalBytes = await ScalarAsync(small, """
            SELECT COALESCE(SUM(length(CAST(body_json AS BLOB))),0) FROM legacy_backup_archives
            WHERE user_id=(SELECT id FROM users WHERE email=$email)
            """, ("$email", smallEmail));
        Assert.True(totalBytes <= quota, $"total archive bytes {totalBytes} exceed quota {quota}");
        var retainedCount = await ScalarAsync(small,
            "SELECT COUNT(*) FROM legacy_backup_archives WHERE user_id=(SELECT id FROM users WHERE email=$email)", ("$email", smallEmail));
        Assert.InRange(retainedCount, 1, 2);

        var oversized = await small.PutAsync("/v1/backups", new
        {
            deviceId = "device-big",
            items = new[] { new { kind = "task", key = "task-big", revision = 1, payload = new { title = new string('a', 400) } } },
        }, smallToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.Equal("backup.quota_exceeded", await ErrorCodeAsync(oversized, HttpStatusCode.RequestEntityTooLarge));
    }

    private static async Task<(string Id, JsonElement Body)> CreateSnapshotAsync(TestServerHost host, string token)
    {
        var response = await host.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var body = document.RootElement.Clone();
        return (body.GetProperty("snapshotId").GetString()!, body);
    }

    private static async Task<string> PutArchiveAsync(TestServerHost host, string token, string key)
    {
        var response = await host.PutAsync("/v1/backups", new
        {
            deviceId = "device-1",
            items = new[] { new { kind = "task", key, revision = 1, payload = new { n = key } } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("code").GetString();
    }

    private static async Task<long> ScalarAsync(TestServerHost host, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection("Data Source=" + host.Options.DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0L : Convert.ToInt64(result);
    }

    private static async Task ExecuteAsync(TestServerHost host, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection("Data Source=" + host.Options.DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
}
