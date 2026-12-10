using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mosaic.Server.Tests;

/// <summary>
/// N47: the aggregate per-user storage cap covers live attachments, legacy backup
/// archives and v2 snapshots. Small caps keep the fixtures tiny.
/// </summary>
public sealed class StorageQuotaTests
{
    private static byte[] Payload(int size, byte seed = 7)
    {
        var bytes = new byte[size];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = (byte)((index * 31 + seed) % 251);
        }

        return bytes;
    }

    [Fact]
    public async Task Attachment_over_total_quota_is_rejected_until_deleted_bytes_are_released()
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            options.UserStorageQuotaBytes = 1000;
            options.AttachmentQuotaBytes = 1_000_000;
            options.AttachmentMaxBytes = 1024;
        });
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var taskId = Guid.NewGuid();
        var firstId = Guid.NewGuid();

        using var first = await AttachmentTests.PutAttachmentAsync(host, token, firstId, taskId, "first.bin", Payload(600));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var secondId = Guid.NewGuid();
        using var rejected = await AttachmentTests.PutAttachmentAsync(host, token, secondId, taskId, "second.bin", Payload(600, 3));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        var error = await TestServerHost.JsonAsync(rejected);
        Assert.Equal("storage.quota_exceeded", TestServerHost.ErrorCode(error));
        Assert.Contains("MB", error.GetProperty("message").GetString());

        // The user removes the first attachment through the same sync command the client uses.
        var operationId = Guid.NewGuid().ToString("N");
        using var removal = await host.PostAsync("/v1/sync/changes", new
        {
            protocol = 2, deviceId = "desktop-quota", kind = "task", key = "task." + taskId,
            payload = new
            {
                id = taskId.ToString(), title = "配额释放", notes = "", isCompleted = false,
                createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z", revision = 1,
                completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
                attachments = Array.Empty<object>(),
            },
            deleted = false, baseServerRevision = 0L, clientRevision = 1L,
            clientOperationId = operationId, idempotencyKey = operationId,
            baseProof = (object?)null,
            attachments = new object[]
            {
                new { id = firstId.ToString("N"), baseServerRevision = 0L, deleted = true, payload = (object?)null },
            },
        }, token);
        Assert.True(removal.StatusCode == HttpStatusCode.OK, await removal.Content.ReadAsStringAsync());

        using var retried = await AttachmentTests.PutAttachmentAsync(host, token, secondId, taskId, "second.bin", Payload(600, 3));
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
    }

    [Fact]
    public async Task Legacy_backup_archive_is_rejected_when_attachments_fill_the_total_quota()
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            options.UserStorageQuotaBytes = 1200;
            options.AttachmentQuotaBytes = 1_000_000;
            options.AttachmentMaxBytes = 2048;
            options.BackupQuotaBytes = 1_000_000;
        });
        var (email, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);

        using var upload = await AttachmentTests.PutAttachmentAsync(
            host, token, Guid.NewGuid(), Guid.NewGuid(), "filler.bin", Payload(800));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        using var response = await host.PutAsync("/v1/backups", new
        {
            deviceId = "device-quota",
            items = new[]
            {
                new { kind = "task", key = "task-quota", revision = 1, payload = new { title = new string('a', 400) } },
            },
        }, token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var error = await TestServerHost.JsonAsync(response);
        Assert.Equal("storage.quota_exceeded", TestServerHost.ErrorCode(error));
        Assert.Contains("MB", error.GetProperty("message").GetString());

        var archived = await ScalarAsync(host, """
            SELECT COUNT(*) FROM legacy_backup_archives
            WHERE user_id=(SELECT id FROM users WHERE email=$email)
            """, ("$email", email));
        Assert.Equal(0L, archived);
    }

    [Fact]
    public async Task Snapshot_over_total_quota_is_rejected_without_writing_a_partial_snapshot()
    {
        // Any non-empty snapshot body exceeds 128 bytes, so the small cap exercises the check
        // without needing a large fixture.
        await using var host = await TestServerHost.StartAsync(options => options.UserStorageQuotaBytes = 128);
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);

        using var response = await host.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-quota" }, token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var error = await TestServerHost.JsonAsync(response);
        Assert.Equal("storage.quota_exceeded", TestServerHost.ErrorCode(error));
        Assert.Contains("MB", error.GetProperty("message").GetString());

        Assert.Equal(0L, await ScalarAsync(host, "SELECT COUNT(*) FROM sync_snapshots"));
        Assert.Equal(0L, await ScalarAsync(host, "SELECT COUNT(*) FROM sync_snapshot_items"));
    }

    [Fact]
    public async Task Manifest_quota_subtracts_backup_archive_and_snapshot_bytes()
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            options.UserStorageQuotaBytes = 2000;
            options.AttachmentQuotaBytes = 1_000_000;
            options.AttachmentMaxBytes = 4096;
        });
        var (email, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);

        var archiveBody = new string('a', 300);
        await ExecuteAsync(host, """
            INSERT INTO legacy_backup_archives(id,user_id,device_id,content_sha256,body_json,received_at)
            VALUES('archive-quota',(SELECT id FROM users WHERE email=$email),'device-quota',$hash,$body,1700000000)
            """, ("$email", email), ("$hash", "a" + new string('0', 63)), ("$body", archiveBody));
        var snapshotBody = new string('b', 200);
        await ExecuteAsync(host, """
            INSERT INTO sync_snapshots(id,user_id,sequence,epoch,floor,cursor,content_sha256,body_json,created_at)
            VALUES('snapshot-quota',(SELECT id FROM users WHERE email=$email),1,'epoch',0,0,$hash,$body,1700000000)
            """, ("$email", email), ("$hash", "b" + new string('0', 63)), ("$body", snapshotBody));

        using var manifestResponse = await host.GetAsync("/v1/attachments", token);
        Assert.Equal(HttpStatusCode.OK, manifestResponse.StatusCode);
        var manifest = await TestServerHost.JsonAsync(manifestResponse);
        Assert.Equal(0L, manifest.GetProperty("usageBytes").GetInt64());
        Assert.Equal(1500L, manifest.GetProperty("quotaBytes").GetInt64());
    }

    [Fact]
    public async Task Existing_usage_over_quota_stays_readable_but_blocks_new_uploads()
    {
        await using var host = await TestServerHost.StartAsync(options =>
        {
            options.UserStorageQuotaBytes = 2000;
            options.AttachmentQuotaBytes = 1_000_000;
            options.AttachmentMaxBytes = 4096;
        });
        var (email, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var existingId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        using var upload = await AttachmentTests.PutAttachmentAsync(host, token, existingId, taskId, "existing.bin", Payload(1500));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        await ExecuteAsync(host, """
            INSERT INTO legacy_backup_archives(id,user_id,device_id,content_sha256,body_json,received_at)
            VALUES('archive-over',(SELECT id FROM users WHERE email=$email),'device-over',$hash,$body,1700000000)
            """, ("$email", email), ("$hash", "c" + new string('0', 63)), ("$body", new string('c', 800)));

        using var manifestResponse = await host.GetAsync("/v1/attachments", token);
        Assert.Equal(HttpStatusCode.OK, manifestResponse.StatusCode);
        var manifest = await TestServerHost.JsonAsync(manifestResponse);
        Assert.Equal(1500L, manifest.GetProperty("usageBytes").GetInt64());
        Assert.Equal(1200L, manifest.GetProperty("quotaBytes").GetInt64());
        Assert.Equal(1, manifest.GetProperty("items").GetArrayLength());
        using var download = await host.GetAsync($"/v1/attachments/{existingId:D}", token);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);

        using var rejected = await AttachmentTests.PutAttachmentAsync(
            host, token, Guid.NewGuid(), taskId, "new.bin", Payload(600, 5));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
        Assert.Equal("storage.quota_exceeded", TestServerHost.ErrorCode(await TestServerHost.JsonAsync(rejected)));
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
}
