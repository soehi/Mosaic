using System.Net;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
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
    public async Task Task_writes_no_longer_archive_versions_and_version_queries_are_gone()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);
        var id = Guid.NewGuid();
        var key = $"task.{id}";
        var storedKey = id.ToString("D");

        var capabilities = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/capabilities", token));
        var features = capabilities.GetProperty("features").EnumerateArray().Select(feature => feature.GetString()!).ToArray();
        Assert.DoesNotContain("taskVersions", features);
        Assert.Contains("stream", features);

        // 新写入不再输出 taskVersion，也不写历史表。
        var created = await server.PostAsync("/v1/sync/changes",
            Command(key, Guid.NewGuid().ToString("N"), 0, TaskPayload(id, "新任务")), token);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var createdBody = await TestServerHost.JsonAsync(created);
        Assert.False(createdBody.GetProperty("change").TryGetProperty("taskVersion", out _));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_task_versions")));

        // 快照 JSON 整体不再包含 taskVersion。
        var snapshot = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        var snapshotBody = await TestServerHost.JsonAsync(snapshot);
        Assert.DoesNotContain("taskVersion", snapshotBody.GetRawText());

        // 既有历史行只读保留：手工插入旧版本行后，代码既不读取也不裁剪。
        var userId = (string)(await ScalarAsync(server, $"SELECT user_id FROM sync_items WHERE item_key='{storedKey}'"))!;
        await ExecuteSqlAsync(server, """
            INSERT INTO sync_task_versions(user_id,task_key,version,server_revision,deleted,payload_json,attachments_json)
            VALUES($user,$key,6,6,0,$payload,'[]')
            """, ("$user", userId), ("$key", storedKey), ("$payload", JsonSerializer.Serialize(TaskPayload(id, "历史 6", 6))));

        // ?version=N 端点已删除，统一返回 404。
        var versionQuery = await server.GetAsync($"/v1/sync/items/task/{key}?version=1", token);
        Assert.Equal(HttpStatusCode.NotFound, versionQuery.StatusCode);
        Assert.Equal("sync.item_not_found", (await TestServerHost.JsonAsync(versionQuery)).GetProperty("code").GetString());

        var other = TestServerHost.AccessToken((await server.RegisterAsync()).Session);
        Assert.Equal(HttpStatusCode.NotFound, (await server.GetAsync($"/v1/sync/items/task/{key}?version=6", other)).StatusCode);
        // 只读：既有行仍在，且写入未新增历史行。
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_task_versions")));
    }

    [Fact]
    public async Task Task_version_query_is_removed_for_every_value()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);
        var id = Guid.NewGuid();
        var key = $"task.{id}";
        var created = await server.PostAsync("/v1/sync/changes",
            Command(key, Guid.NewGuid().ToString("N"), 0, TaskPayload(id)), token);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());

        foreach (var path in new[]
        {
            $"/v1/sync/items/task/{key}?version=1",
            $"/v1/sync/items/task/{key}?version=abc",
            $"/v1/sync/items/task/{key}?version=0",
            $"/v1/sync/items/setting/theme?version=1"
        })
        {
            var response = await server.GetAsync(path, token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("sync.item_not_found", (await TestServerHost.JsonAsync(response)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Noop_task_write_replays_receipt_without_new_change_or_version()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);
        var id = Guid.NewGuid();
        var key = $"task.{id}";

        var created = await server.PostAsync("/v1/sync/changes",
            Command(key, Guid.NewGuid().ToString("N"), 0, TaskPayload(id, "无变化", 1)), token);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        Assert.Equal("1", (await TestServerHost.JsonAsync(created)).GetProperty("ackCursor").GetString());

        // 同内容再写一次：revision 与 updatedAtUtc 不参与内容比较，走 HasSameContent 的 noop 早返回。
        var noop = Command(key, Guid.NewGuid().ToString("N"), 1, TaskPayload(id, "无变化", 2), clientRevision: 2);
        foreach (var replayed in new[] { false, true })
        {
            var response = await server.PostAsync("/v1/sync/changes", noop, token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var body = await TestServerHost.JsonAsync(response);
            Assert.Equal(replayed, body.GetProperty("replayed").GetBoolean());
            Assert.Equal("applied", body.GetProperty("outcome").GetString());
            Assert.Empty(body.GetProperty("changes").EnumerateArray());
            Assert.Equal("1", body.GetProperty("ackCursor").GetString());
            Assert.Equal(1, body.GetProperty("change").GetProperty("serverRevision").GetInt64());
            Assert.False(body.GetProperty("change").TryGetProperty("taskVersion", out _));
            Assert.False(string.IsNullOrEmpty(body.GetProperty("epoch").GetString()));
        }

        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_changes")));
        Assert.Equal(2, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_commands")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_task_versions")));
    }

    [Fact]
    public async Task Restored_task_clears_archive_timestamp_and_keeps_restore_timestamp()
    {
        await using var server = await TestServerHost.StartAsync();
        var (_, _, session) = await server.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var id = Guid.NewGuid();
        var key = id.ToString("D");
        const string archivedAt = "2026-01-01T01:00:00Z";
        const string restoredAt = "2026-01-01T02:00:00Z";
        var archived = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(TaskPayload(id)))!.AsObject();
        archived["archivedAtUtc"] = archivedAt;
        archived["updatedAtUtc"] = archivedAt;
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", Command(key, "00000000000040008000000000000071", 0, archived), token)).StatusCode);
        var restored = (System.Text.Json.Nodes.JsonObject)archived.DeepClone();
        restored["revision"] = 2;
        restored["updatedAtUtc"] = restoredAt;
        restored["archivedAtUtc"] = null;
        restored["restoredAtUtc"] = restoredAt;
        var response = await server.PostAsync("/v1/sync/changes", Command(key, "00000000000040008000000000000072", 1, restored, clientRevision: 2, deviceId: "android-b"), token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var page = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/pull?deviceId=desktop-c&cursor=1", token));
        var payload = Assert.Single(page.GetProperty("changes").EnumerateArray()).GetProperty("payload");
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("archivedAtUtc").ValueKind);
        Assert.Equal(restoredAt, payload.GetProperty("restoredAtUtc").GetString());

        restored["revision"] = 3;
        restored["restoredAtUtc"] = "invalid-date";
        var invalid = await server.PostAsync("/v1/sync/changes",
            Command(key, "00000000000040008000000000000073", 2, restored, clientRevision: 3), token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matching_revision_can_be_updated_from_another_device(bool sendOtherDeviceProof)
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-source@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var id = Guid.NewGuid();
        var key = id.ToString("D");
        const string createOperation = "00000000000040008000000000000011";
        var first = Command(key, createOperation, 0, TaskPayload(id));
        Assert.Equal(HttpStatusCode.OK, (await server.PostAsync("/v1/sync/changes", first, token)).StatusCode);

        var proof = sendOtherDeviceProof ? new { sourceOperation = createOperation } : null;
        var updatedPayload = TaskPayload(id, "更新", 2);
        var update = Command(key, "00000000000040008000000000000012", 1, updatedPayload, proof, clientRevision: 2, deviceId: "desktop-b");
        var written = await server.PostAsync("/v1/sync/changes", update, token);
        Assert.True(written.StatusCode == HttpStatusCode.OK, await written.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await written.Content.ReadAsStringAsync());
        Assert.Equal(2, receipt.RootElement.GetProperty("change").GetProperty("serverRevision").GetInt64());

        var repeat = await server.PostAsync("/v1/sync/changes", update, token);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        using var replay = JsonDocument.Parse(await repeat.Content.ReadAsStringAsync());
        Assert.True(replay.RootElement.GetProperty("replayed").GetBoolean());
        Assert.Equal(2, replay.RootElement.GetProperty("change").GetProperty("serverRevision").GetInt64());

        var stale = Command(key, "00000000000040008000000000000013", 1, TaskPayload(id, "过期修改", 2), clientRevision: 2);
        var samePayload = Command(key, "00000000000040008000000000000014", 1, updatedPayload, clientRevision: 2);
        foreach (var command in new[] { stale, samePayload })
        {
            var rejected = await server.PostAsync("/v1/sync/changes", command, token);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            using var conflict = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
            Assert.Equal("sync.conflict", conflict.RootElement.GetProperty("code").GetString());
            Assert.Equal(2, conflict.RootElement.GetProperty("details").GetProperty("current").GetProperty("serverRevision").GetInt64());
        }

        var otherAccount = (await server.RegisterAsync("v2-other-owner@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var otherWrite = await server.PostAsync("/v1/sync/changes", update, otherAccount);
        Assert.Equal(HttpStatusCode.Conflict, otherWrite.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.GetAsync($"/v1/sync/items/task/{key}", otherAccount)).StatusCode);

        var pull = await server.GetAsync("/v1/sync/pull?deviceId=desktop-a&cursor=1", token);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        using var page = JsonDocument.Parse(await pull.Content.ReadAsStringAsync());
        var change = Assert.Single(page.RootElement.GetProperty("changes").EnumerateArray());
        Assert.Equal(2, change.GetProperty("serverRevision").GetInt64());
        Assert.Equal("更新", change.GetProperty("payload").GetProperty("title").GetString());
        Assert.Equal(2, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_commands")));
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
    public async Task Pull_below_floor_returns_contract_cursor_invalid_code()
    {
        await using var server = await TestServerHost.StartAsync();
        var registered = await server.RegisterAsync();
        var token = registered.Session.GetProperty("accessToken").GetString()!;
        var taskId = Guid.NewGuid();
        var sent = await server.PostAsync("/v1/sync/changes",
            Command("task." + taskId, "00000000000040008000000000000004", 0, TaskPayload(taskId)), token);
        Assert.True(sent.StatusCode == HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        await using (var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath))
        {
            await connection.OpenAsync();
            var update = connection.CreateCommand();
            update.CommandText = "UPDATE sync_epochs SET floor=2 WHERE user_id=(SELECT id FROM users WHERE email=$email)";
            update.Parameters.AddWithValue("$email", registered.Email);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var pull = await server.GetAsync("/v1/sync/pull?deviceId=desktop-a&cursor=1", token);
        Assert.Equal(HttpStatusCode.Conflict, pull.StatusCode);
        using var body = JsonDocument.Parse(await pull.Content.ReadAsStringAsync());
        Assert.Equal("sync.cursor_invalid", body.RootElement.GetProperty("code").GetString());
        Assert.True(body.RootElement.GetProperty("details").GetProperty("requiresSnapshot").GetBoolean());
        Assert.Equal(2, body.RootElement.GetProperty("details").GetProperty("floor").GetInt64());
    }

    [Fact]
    public async Task Snapshot_attachment_with_null_added_at_utc_serializes_valid_default()
    {
        await using var server = await TestServerHost.StartAsync();
        var registered = await server.RegisterAsync();
        var token = registered.Session.GetProperty("accessToken").GetString()!;
        var taskId = Guid.NewGuid();
        var sent = await server.PostAsync("/v1/sync/changes",
            Command("task." + taskId, "00000000000040008000000000000005", 0, TaskPayload(taskId)), token);
        Assert.True(sent.StatusCode == HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        var attachmentId = Guid.NewGuid().ToString("N");
        await using (var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath))
        {
            await connection.OpenAsync();
            var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO attachments(id,user_id,task_id,file_name,size_bytes,sha256,created_at,updated_at,server_revision,deleted) VALUES($id,(SELECT id FROM users WHERE email=$email),$task,'photo.bin',10,'abc',0,0,1,0)";
            insert.Parameters.AddWithValue("$id", attachmentId);
            insert.Parameters.AddWithValue("$email", registered.Email);
            insert.Parameters.AddWithValue("$task", taskId.ToString("D"));
            Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        }

        var capabilities = await server.GetAsync("/v1/sync/capabilities", token);
        Assert.Equal(HttpStatusCode.OK, capabilities.StatusCode);
        using var caps = JsonDocument.Parse(await capabilities.Content.ReadAsStringAsync());
        var snapshot = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        Assert.True(snapshot.StatusCode == HttpStatusCode.OK, await snapshot.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        Assert.Equal(caps.RootElement.GetProperty("epoch").GetString(), body.RootElement.GetProperty("epoch").GetString());
        var item = body.RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(taskId.ToString("D"), item.GetProperty("key").GetString());
        var attachment = Assert.Single(item.GetProperty("attachments").EnumerateArray());
        Assert.Equal(attachmentId, attachment.GetProperty("id").GetString());
        Assert.Equal(taskId.ToString("D"), attachment.GetProperty("taskId").GetString());
        Assert.Equal("photo.bin", attachment.GetProperty("fileName").GetString());
        Assert.Equal(10, attachment.GetProperty("sizeBytes").GetInt64());
        Assert.Equal("abc", attachment.GetProperty("sha256").GetString());
        Assert.Equal("1970-01-01T00:00:00.0000000Z", attachment.GetProperty("addedAtUtc").GetString());
        Assert.Equal(1, attachment.GetProperty("serverRevision").GetInt64());
        Assert.False(attachment.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task Capabilities_reports_the_real_epoch_matching_items_and_snapshots()
    {
        await using var server = await TestServerHost.StartAsync();
        var registered = await server.RegisterAsync();
        var token = registered.Session.GetProperty("accessToken").GetString()!;

        var first = await server.GetAsync("/v1/sync/capabilities", token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var epoch = firstBody.RootElement.GetProperty("epoch").GetString();
        Assert.Matches("^[0-9a-f]{32}$", epoch);
        Assert.Equal("ready", firstBody.RootElement.GetProperty("migrationState").GetString());
        Assert.Equal("v2", firstBody.RootElement.GetProperty("migrationStateDetail").GetString());
        Assert.Equal(Mosaic.Server.Health.HealthEndpoints.Version, firstBody.RootElement.GetProperty("serverVersion").GetString());

        // Probing twice must not rotate the epoch.
        var second = await server.GetAsync("/v1/sync/capabilities", token);
        using var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(epoch, secondBody.RootElement.GetProperty("epoch").GetString());

        var taskId = Guid.NewGuid();
        var sent = await server.PostAsync("/v1/sync/changes",
            Command("task." + taskId, "00000000000040008000000000000031", 0, TaskPayload(taskId)), token);
        Assert.True(sent.StatusCode == HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());

        var item = await server.GetAsync($"/v1/sync/items/task/{taskId:D}", token);
        Assert.Equal(HttpStatusCode.OK, item.StatusCode);
        using var itemBody = JsonDocument.Parse(await item.Content.ReadAsStringAsync());
        Assert.Equal(epoch, itemBody.RootElement.GetProperty("epoch").GetString());

        var snapshot = await server.PostAsync("/v1/sync/snapshots", new { deviceId = "desktop-a" }, token);
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        using var snapshotBody = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
        Assert.Equal(epoch, snapshotBody.RootElement.GetProperty("epoch").GetString());
    }

    [Fact]
    public async Task Capabilities_keeps_a_legacy_account_readable_without_creating_an_epoch()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = (await server.RegisterAsync("v2-legacy-caps@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using (var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = $"""
                INSERT INTO backups(id,user_id,device_id,content_sha256,created_at,size_bytes,item_count,server_revision,sync_cursor)
                VALUES('legacy-caps',(SELECT id FROM users WHERE email='v2-legacy-caps@example.com'),'desktop-old','deadbeef',{now},10,0,0,0);
                """;
            await command.ExecuteNonQueryAsync();
        }

        var response = await server.GetAsync("/v1/sync/capabilities", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("legacy", body.RootElement.GetProperty("migrationState").GetString());
        Assert.Equal("", body.RootElement.GetProperty("epoch").GetString());
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_epochs")));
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

    private static async Task<(string ArchiveId, string Token, TestServerHost Server)> QuarantineLegacyAsync(
        TestServerHost server, string email, object[] items, string deviceId = "desktop-old")
    {
        var token = (await server.RegisterAsync(email, "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var put = await server.PutAsync("/v1/backups", new { deviceId, items }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal("backup.legacy_write_unsupported", body.RootElement.GetProperty("code").GetString());
        var archiveId = body.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        return (archiveId, token, server);
    }

    private static async Task<JsonElement> ImportAsync(TestServerHost server, string token, string archiveId)
    {
        var response = await server.PostAsync($"/v1/sync/migrations/legacy-backups/{archiveId}/import", null, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    /// <summary>
    /// Seeds a v1-era <c>backups</c>/<c>backup_items</c> pair whose stored digest matches its
    /// canonical items, or a caller-supplied digest so a tampered row can be simulated.
    /// Set <paramref name="canonicalizePayload"/> to <c>false</c> to store the payload strings
    /// verbatim (for rows whose JSON is malformed and cannot be parsed).
    /// </summary>
    private static async Task InsertHistoricalBackupAsync(
        TestServerHost server,
        string email,
        string backupId,
        IReadOnlyList<(string Kind, string Key, long Revision, string PayloadJson)> items,
        string? contentSha256 = null,
        string deviceId = "desktop-old",
        bool canonicalizePayload = true)
    {
        var stored = canonicalizePayload
            ? items
                .Select(item => (item.Kind, item.Key, item.Revision,
                    PayloadJson: Mosaic.Server.Backups.JsonCanonicalizer.CanonicalString(JsonDocument.Parse(item.PayloadJson).RootElement)))
                .ToArray()
            : items.Select(item => (item.Kind, item.Key, item.Revision, item.PayloadJson)).ToArray();
        var hash = contentSha256 ?? LegacyContentHash(stored);
        await using var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await connection.OpenAsync();
        var header = connection.CreateCommand();
        header.CommandText = """
            INSERT INTO backups(id,user_id,device_id,content_sha256,created_at,size_bytes,item_count,server_revision,sync_cursor)
            VALUES($id,(SELECT id FROM users WHERE email=$email),$device,$hash,$now,10,$count,0,0);
            """;
        header.Parameters.AddWithValue("$id", backupId);
        header.Parameters.AddWithValue("$email", email);
        header.Parameters.AddWithValue("$device", deviceId);
        header.Parameters.AddWithValue("$hash", hash);
        header.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        header.Parameters.AddWithValue("$count", stored.Length);
        await header.ExecuteNonQueryAsync();

        for (var index = 0; index < stored.Length; index++)
        {
            var item = stored[index];
            var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO backup_items(id,backup_id,kind,item_key,payload_json,revision)
                VALUES($id,$backup,$kind,$key,$payload,$revision);
                """;
            insert.Parameters.AddWithValue("$id", $"{backupId}-item-{index}");
            insert.Parameters.AddWithValue("$backup", backupId);
            insert.Parameters.AddWithValue("$kind", item.Kind);
            insert.Parameters.AddWithValue("$key", item.Key);
            insert.Parameters.AddWithValue("$payload", item.PayloadJson);
            insert.Parameters.AddWithValue("$revision", item.Revision);
            await insert.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// Test-side mirror of the retired v1 content digest: canonical payloads folded into the
    /// <c>{"items":[{"kind","key","revision","payload"}]}</c> envelope sorted by kind/key ordinal.
    /// </summary>
    private static string LegacyContentHash(IEnumerable<(string Kind, string Key, long Revision, string PayloadJson)> items)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var item in items.OrderBy(entry => entry.Kind, StringComparer.Ordinal).ThenBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("kind", item.Kind);
                writer.WriteString("key", item.Key);
                writer.WriteNumber("revision", item.Revision);
                writer.WritePropertyName("payload");
                writer.WriteRawValue(item.PayloadJson, skipInputValidation: false);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    [Fact]
    public async Task Legacy_archive_import_establishes_baseline_and_later_sync_works()
    {
        // a) 有现存任务归档：归档 → 导入建基线 → /v1/sync/changes 不再 migration_required。
        var id = Guid.NewGuid();
        var server = await TestServerHost.StartAsync();
        var (archiveId, token, _) = await QuarantineLegacyAsync(server, "v2-migrate-a@example.com",
        [
            new { kind = "task", key = "task." + id.ToString("D"), revision = 4L, payload = TaskPayload(id, "旧桌面任务", 4) },
        ]);
        var imported = await ImportAsync(server, token, archiveId);
        Assert.Equal(1, imported.GetProperty("imported").GetInt32());
        Assert.Equal(0, imported.GetProperty("conflicts").GetInt32());
        Assert.False(imported.GetProperty("migrationRequired").GetBoolean());
        // 规范化后键为裸 guid；pull 流出的是规范键（不再带 task. 前缀）。
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, $"SELECT COUNT(*) FROM sync_items WHERE kind='task' AND item_key='{id.ToString("D")}'")));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, $"SELECT COUNT(*) FROM sync_changes WHERE kind='task' AND item_key='{id.ToString("D")}'")));
        // 迁移门已放行：base=0 新键命令正常受理（未迁移前会 409 sync.migration_required）。
        var fresh = Guid.NewGuid();
        var command = Command("task." + fresh, "00000000000040008000000000000001", 0, TaskPayload(fresh, "迁移后新增"));
        var pushed = await server.PostAsync("/v1/sync/changes", command, token);
        Assert.True(pushed.StatusCode == HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync());
        // 导入项可被 pull 流出，payload 保持归档内容。
        var pull = await server.GetAsync("/v1/sync/pull?deviceId=desktop-a&cursor=0", token);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        using var page = JsonDocument.Parse(await pull.Content.ReadAsStringAsync());
        Assert.Contains(page.RootElement.GetProperty("changes").EnumerateArray(),
            c => c.GetProperty("key").GetString() == id.ToString("D") && c.GetProperty("payload").GetProperty("title").GetString() == "旧桌面任务");
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Legacy_base_zero_applies_only_to_the_original_upload()
    {
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var email = "v2-proof@example.com";
        var token = (await server.RegisterAsync(email, "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        const string uploader = "desktop-uploader";
        var put = await server.PutAsync("/v1/backups", new
        {
            deviceId = uploader,
            items = new[] { new { kind = "task", key = "task." + id.ToString("D"), revision = 3L, payload = TaskPayload(id, "迁移项", 3) } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        var imported = await ImportAsync(server, token, archiveId);
        Assert.Equal(1, imported.GetProperty("imported").GetInt32());
        // 同一可信迁移事务已为上传设备写入读证明，且 revision 指向导入行。
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server,
            $"SELECT COUNT(*) FROM sync_read_proofs WHERE device_id='{uploader}' AND item_key='{id.ToString("D")}' AND server_revision=1")));

        // 其他设备读取导入项后，也必须提交该项的真实版本。
        var pull = await server.GetAsync("/v1/sync/pull?deviceId=desktop-other&cursor=0", token);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server,
            "SELECT COUNT(*) FROM sync_read_proofs WHERE device_id='desktop-other' AND server_revision=1")));
        var staleBase = Command("task." + id, "00000000000040008000000000000043", 0,
            TaskPayload(id, "其他设备的旧队列", 4), clientRevision: 4, deviceId: "desktop-other");
        var otherDevice = await server.PostAsync("/v1/sync/changes", staleBase, token);
        Assert.Equal(HttpStatusCode.Conflict, otherDevice.StatusCode);
        using var otherDeviceBody = JsonDocument.Parse(await otherDevice.Content.ReadAsStringAsync());
        Assert.Equal("sync.conflict", otherDeviceBody.RootElement.GetProperty("code").GetString());

        // 上传设备可以补交导入前留下的 base=0 命令。
        var uploaderCommand = Command("task." + id, "00000000000040008000000000000041", 0,
            TaskPayload(id, "上传设备编辑", 4), clientRevision: 4, deviceId: uploader);
        var accepted = await server.PostAsync("/v1/sync/changes", uploaderCommand, token);
        Assert.True(accepted.StatusCode == HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal("applied", receipt.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, receipt.RootElement.GetProperty("change").GetProperty("serverRevision").GetInt64());

        // 权威项已有正式 v2 写入后，导入设备的另一条 base=0 命令也会冲突。
        var nextLegacyCommand = Command("task." + id, "00000000000040008000000000000042", 0,
            TaskPayload(id, "再次提交旧基准", 5), clientRevision: 5, deviceId: uploader);
        var rejected = await server.PostAsync("/v1/sync/changes", nextLegacyCommand, token);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var rejectedBody = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("sync.conflict", rejectedBody.RootElement.GetProperty("code").GetString());
        // 权威项仍为上传设备提交的版本，未被其他设备覆盖。
        await using var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await connection.OpenAsync();
        var titleCommand = connection.CreateCommand();
        titleCommand.CommandText = $"SELECT payload_json FROM sync_items WHERE user_id=(SELECT id FROM users WHERE email='{email}') AND item_key='{id.ToString("D")}'";
        var payloadJson = (string)(await titleCommand.ExecuteScalarAsync())!;
        using var authoritative = JsonDocument.Parse(payloadJson);
        Assert.Equal("上传设备编辑", authoritative.RootElement.GetProperty("title").GetString());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Legacy_account_without_read_proof_still_accepts_uploader_base_zero_command()
    {
        // 模拟 0.1.3 已导入旧归档但未记录读取证明的存量账户。
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var email = "v2-backfill@example.com";
        var token = (await server.RegisterAsync(email, "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        const string uploader = "desktop-backfill";
        var put = await server.PutAsync("/v1/backups", new
        {
            deviceId = uploader,
            items = new[] { new { kind = "task", key = "task." + id.ToString("D"), revision = 2L, payload = TaskPayload(id, "存量迁移项", 2) } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        Assert.Equal(1, (await ImportAsync(server, token, archiveId)).GetProperty("imported").GetInt32());
        // 模拟存量账户：0.1.3 导入时未写证明。
        await using (var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath))
        {
            await connection.OpenAsync();
            var cleanup = connection.CreateCommand();
            cleanup.CommandText = "DELETE FROM sync_read_proofs WHERE device_id='" + uploader + "'";
            await cleanup.ExecuteNonQueryAsync();
        }
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, $"SELECT COUNT(*) FROM sync_read_proofs WHERE device_id='{uploader}'")));

        var uploaderCommand = Command("task." + id, "00000000000040008000000000000051", 0,
            TaskPayload(id, "存量账户编辑", 3), clientRevision: 3, deviceId: uploader);
        var accepted = await server.PostAsync("/v1/sync/changes", uploaderCommand, token);
        Assert.True(accepted.StatusCode == HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal("applied", receipt.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, receipt.RootElement.GetProperty("change").GetProperty("serverRevision").GetInt64());
        Assert.Equal(2, Convert.ToInt64(await ScalarAsync(server, $"SELECT server_revision FROM sync_read_proofs WHERE device_id='{uploader}' AND item_key='{id.ToString("D")}'")));

        var otherCommand = Command("task." + id, "00000000000040008000000000000052", 0,
            TaskPayload(id, "其他设备写入尝试", 3), clientRevision: 3, deviceId: "desktop-no-archive");
        var rejected = await server.PostAsync("/v1/sync/changes", otherCommand, token);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var rejectedBody = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("sync.conflict", rejectedBody.RootElement.GetProperty("code").GetString());
        await using var verify = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await verify.OpenAsync();
        var titleCommand = verify.CreateCommand();
        titleCommand.CommandText = $"SELECT payload_json FROM sync_items WHERE user_id=(SELECT id FROM users WHERE email='{email}') AND item_key='{id.ToString("D")}'";
        using var authoritative = JsonDocument.Parse((string)(await titleCommand.ExecuteScalarAsync())!);
        Assert.Equal("存量账户编辑", authoritative.RootElement.GetProperty("title").GetString());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Empty_legacy_archive_imports_baseline_without_touching_authoritative_state()
    {
        // b) 空 items=[] 归档：不再 400，正常隔离；导入建空基线，不插入项也不删除既有项。
        var server = await TestServerHost.StartAsync();
        var (archiveId, token, _) = await QuarantineLegacyAsync(server, "v2-migrate-b@example.com", []);
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM legacy_backup_archives")));
        var imported = await ImportAsync(server, token, archiveId);
        Assert.Equal(0, imported.GetProperty("imported").GetInt32());
        Assert.Equal(0, imported.GetProperty("conflicts").GetInt32());
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_migration_conflicts")));
        // 建基线后同步门放行。
        var id = Guid.NewGuid();
        var command = Command("task." + id, "00000000000040008000000000000002", 0, TaskPayload(id, "空基线后首推"));
        var pushed = await server.PostAsync("/v1/sync/changes", command, token);
        Assert.True(pushed.StatusCode == HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Repeated_import_of_same_archive_replays_same_result()
    {
        // c) 同一归档重复 import：结果幂等，不重复插入项、不翻倍候选。
        var id = Guid.NewGuid();
        var server = await TestServerHost.StartAsync();
        var (archiveId, token, _) = await QuarantineLegacyAsync(server, "v2-migrate-c@example.com",
        [
            new { kind = "task", key = "task." + id.ToString("D"), revision = 1L, payload = TaskPayload(id) },
        ]);
        var first = await ImportAsync(server, token, archiveId);
        var second = await ImportAsync(server, token, archiveId);
        Assert.Equal(first.GetProperty("imported").GetInt32(), second.GetProperty("imported").GetInt32());
        Assert.Equal(first.GetProperty("epoch").GetString(), second.GetProperty("epoch").GetString());
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_changes")));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Late_import_on_v2_account_only_replays_receipt()
    {
        // d) 已是 v2 的账户收到同一归档的迟到 import：只重放回执，不插入新项、不视为新的 v2 写入授权。
        var id = Guid.NewGuid();
        var server = await TestServerHost.StartAsync();
        var (archiveId, token, _) = await QuarantineLegacyAsync(server, "v2-migrate-d@example.com",
        [
            new { kind = "task", key = "task." + id.ToString("D"), revision = 1L, payload = TaskPayload(id) },
        ]);
        var first = await ImportAsync(server, token, archiveId);
        var epochBefore = await ScalarAsync(server, "SELECT epoch FROM sync_epochs");
        // v2 之后的正常写入：新任务经命令通道进入权威状态。
        var other = Guid.NewGuid();
        var command = Command("task." + other, "00000000000040008000000000000003", 0, TaskPayload(other, "v2 新任务"));
        var pushed = await server.PostAsync("/v1/sync/changes", command, token);
        Assert.True(pushed.StatusCode == HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync());
        var second = await ImportAsync(server, token, archiveId);
        Assert.Equal(first.GetProperty("epoch").GetString(), second.GetProperty("epoch").GetString());
        Assert.Equal(first.GetProperty("imported").GetInt32(), second.GetProperty("imported").GetInt32());
        Assert.Equal(first.GetProperty("conflicts").GetInt32(), second.GetProperty("conflicts").GetInt32());
        Assert.Equal(2, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_items")));
        Assert.Equal(epochBefore, await ScalarAsync(server, "SELECT epoch FROM sync_epochs"));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Base_zero_command_on_pending_candidate_key_is_rejected()
    {
        // e) base=0 命令落在 pending 迁移候选键上：409 sync.migration_conflict，不被普通写覆盖。
        // 候选来源用升级安装的真实形态：v1 历史备份行（backups+backup_items）只存在于
        // 旧备份的键在导入时成为 legacy_snapshot 候选，而键本身没有权威行。
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var token = (await server.RegisterAsync("v2-migrate-e@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var payload = System.Text.Json.JsonSerializer.Serialize(new { id = id.ToString(), title = "旧备份独有" });
        await InsertHistoricalBackupAsync(server, "v2-migrate-e@example.com", "hist-1",
            [("task", id.ToString(), 1L, payload)]);
        // v2 门已生效：上传空归档建基线，导入时历史 backup_items 行的键成为 legacy_snapshot 候选。
        var put = await server.PutAsync("/v1/backups", new { deviceId = "desktop-old", items = Array.Empty<object>() }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        var imported = await ImportAsync(server, token, archiveId);
        Assert.Equal(1, imported.GetProperty("conflicts").GetInt32());
        Assert.Equal(0, imported.GetProperty("imported").GetInt32());
        // base=0 命令对候选键被拦截。
        var attempt = Command("task." + id, "00000000000040008000000000000006", 0, TaskPayload(id, "试图覆盖"));
        var blocked = await server.PostAsync("/v1/sync/changes", attempt, token);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var blockedBody = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Equal("sync.migration_conflict", blockedBody.RootElement.GetProperty("code").GetString());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Tampered_historical_backup_is_skipped_before_review()
    {
        // 迁移读取历史备份前重算摘要：被篡改的 backup_items 不进入候选，只留下可诊断日志。
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var token = (await server.RegisterAsync("v2-hist-tamper@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var payload = System.Text.Json.JsonSerializer.Serialize(new { id = id.ToString(), title = "原始内容" });
        await InsertHistoricalBackupAsync(server, "v2-hist-tamper@example.com", "hist-tamper",
            [("task", id.ToString(), 1L, payload)]);

        // 篡改 backup_items 的 payload，但保留 backups.content_sha256 不变。
        await using (var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath))
        {
            await connection.OpenAsync();
            var tamper = connection.CreateCommand();
            tamper.CommandText = "UPDATE backup_items SET payload_json=$payload WHERE backup_id='hist-tamper'";
            tamper.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.Serialize(new { id = id.ToString(), title = "被篡改" }));
            await tamper.ExecuteNonQueryAsync();
        }

        var put = await server.PutAsync("/v1/backups", new { deviceId = "desktop-old", items = Array.Empty<object>() }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        var imported = await ImportAsync(server, token, archiveId);

        Assert.Equal(0, imported.GetProperty("conflicts").GetInt32());
        Assert.Equal(0, imported.GetProperty("imported").GetInt32());
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_migration_conflicts")));
        Assert.Contains(server.Logs.Messages, line => line.Contains("content hash mismatch") && line.Contains("hist-tamper"));
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Verified_historical_backup_still_enters_review()
    {
        // 摘要相符的合法历史备份仍按原流程进入 legacy_snapshot 候选。
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var token = (await server.RegisterAsync("v2-hist-valid@example.com", "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        var payload = System.Text.Json.JsonSerializer.Serialize(new { id = id.ToString(), title = "合法历史" });
        await InsertHistoricalBackupAsync(server, "v2-hist-valid@example.com", "hist-valid",
            [("task", id.ToString(), 1L, payload)]);

        var put = await server.PutAsync("/v1/backups", new { deviceId = "desktop-old", items = Array.Empty<object>() }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;
        var imported = await ImportAsync(server, token, archiveId);

        Assert.Equal(1, imported.GetProperty("conflicts").GetInt32());
        Assert.Equal(0, imported.GetProperty("imported").GetInt32());
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_migration_conflicts WHERE source='legacy_snapshot'")));
        Assert.DoesNotContain(server.Logs.Messages, line => line.Contains("content hash mismatch"));
        await server.DisposeAsync();
    }

    [Theory]
    [InlineData("{", "JsonReaderException")]
    [InlineData("", "ArgumentException")]
    public async Task Unreadable_historical_backup_payload_skips_without_failing_import(string payloadJson, string expectedErrorType)
    {
        // 半写坏/非法历史 payload：摘要无法重算时必须按“无有效历史备份”继续，
        // 不能把异常冒泡成 400/500 并让 import_state 永远停在 pending。
        var server = await TestServerHost.StartAsync();
        var id = Guid.NewGuid();
        var email = "v2-hist-broken@example.com";
        var token = (await server.RegisterAsync(email, "ValidPass123!")).Session.GetProperty("accessToken").GetString()!;
        await InsertHistoricalBackupAsync(server, email, "hist-broken",
            [("task", id.ToString(), 1L, payloadJson)], contentSha256: "deadbeef", canonicalizePayload: false);

        var put = await server.PutAsync("/v1/backups", new { deviceId = "desktop-old", items = Array.Empty<object>() }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;

        var imported = await ImportAsync(server, token, archiveId); // 断言 200
        Assert.Equal(0, imported.GetProperty("imported").GetInt32());
        Assert.Equal(0, imported.GetProperty("conflicts").GetInt32());
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_migration_conflicts")));
        Assert.Contains(server.Logs.Messages,
            line => line.Contains("cannot be validated") && line.Contains("hist-broken") && line.Contains(expectedErrorType));
        // 导入事务已提交：归档不再停留在 pending。
        var state = (string)(await ScalarAsync(server, $"SELECT import_state FROM legacy_backup_archives WHERE id='{archiveId}'"))!;
        Assert.NotEqual("pending", state);
        Assert.Contains("\"imported\":0", state);
        await server.DisposeAsync();
    }

    [Fact]
    public void Legacy_content_hash_matches_golden_vector()
    {
        // 固定输入 → 固定 SHA-256。向量由独立实现（Python hashlib）对以下字节计算：
        // {"items":[{"kind":"task","key":"11111111-1111-1111-1111-111111111111","revision":7,
        //   "payload":{"id":"11111111-1111-1111-1111-111111111111","title":"黄金向量"}}]}
        // 生产实现与测试镜像都必须命中同一十六进制，防止两边一起漂移。
        const string payload = """{"id":"11111111-1111-1111-1111-111111111111","title":"黄金向量"}""";
        (string Kind, string Key, long Revision, string PayloadJson)[] items =
            [("task", "11111111-1111-1111-1111-111111111111", 7L, payload)];
        const string expected = "7dfe938a8b2a023cc9991887d362f9e7ac61f69d77bec4b6fef1f37c30a38513";
        Assert.Equal(expected, Mosaic.Server.Sync.SyncService.ComputeLegacyContentHash(items));
        Assert.Equal(expected, LegacyContentHash(items));
    }

    [Fact]
    public async Task Migration_normalizes_legacy_task_keys_in_changes_log()
    {
        // 定案 2：EstablishBaselineAsync 同一事务规范化 sync_changes.item_key，
        // 带 task. 前缀的历史变更行迁移后仍能被 pull 正常流出。
        var path = Path.Combine(Path.GetTempPath(), "mosaic-v2", Guid.NewGuid() + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bootstrap = new Mosaic.Server.Data.Database(path);
        await new Mosaic.Server.Data.DatabaseMigrator(bootstrap, TimeProvider.System).ApplyAsync();
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            var user = connection.CreateCommand();
            user.CommandText = """
                INSERT INTO users(id,email,password_salt,password_hash,created_at,email_verified_at) VALUES('u1','u1@example.com',x'00',x'00',1,1)
                """;
            await user.ExecuteNonQueryAsync();
            var epoch = connection.CreateCommand();
            epoch.CommandText = """
                INSERT INTO sync_epochs(user_id,epoch,migration_state,cursor,floor,created_at) VALUES('u1','e0','legacy',5,0,1)
                """;
            await epoch.ExecuteNonQueryAsync();
            var change = connection.CreateCommand();
            change.CommandText = """
                INSERT INTO sync_changes(user_id,server_revision,kind,item_key,deleted,payload_json,device_id,created_at) VALUES('u1',5,'task','task.AAAA',0,'{"id":"aaaa"}','d1',1)
                """;
            await change.ExecuteNonQueryAsync();
        }
        var database = new Mosaic.Server.Data.Database(path);
        await database.WriteAsync(async (connection, tx, ct) =>
        {
            await Mosaic.Server.Sync.V2State.EstablishBaselineAsync(connection, tx, "u1", "legacy-import", 2, ct);
            return true;
        }, CancellationToken.None);
        await using (var verify = new SqliteConnection("Data Source=" + path))
        {
            await verify.OpenAsync();
            var scalar = verify.CreateCommand();
            scalar.CommandText = "SELECT item_key FROM sync_changes WHERE user_id='u1' AND kind='task'";
            var key = (string)(await scalar.ExecuteScalarAsync())!;
            Assert.Equal("aaaa", key);
        }
        SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    [Fact]
    public async Task V2_schema_upgrades_existing_v1_install_to_task_version_history()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-v2", Guid.NewGuid() + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var connection = new SqliteConnection("Data Source=" + path))
        {
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = Mosaic.Server.Data.Schema.Migration1 + Mosaic.Server.Data.Schema.Migration2 + Mosaic.Server.Data.Schema.Migration3 + Mosaic.Server.Data.Schema.Migration4;
            await command.ExecuteNonQueryAsync();
            command.CommandText = """
                CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY,name TEXT NOT NULL,applied_at INTEGER NOT NULL);
                INSERT INTO schema_migrations(version,name,applied_at) VALUES(1,'initial',0),(2,'sessions',0),(3,'attachments',0),(4,'pairing',0);
                INSERT INTO users(id,email,password_salt,password_hash,created_at,email_verified_at) VALUES('u1','upgrade@example.com',x'00',x'00',1,1);
                INSERT INTO sync_items(user_id,kind,item_key,server_revision,deleted,payload_json,updated_at) VALUES
                    ('u1','task','TASK.AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA',9,0,'{"title":"current"}',1),
                    ('u1','task','task.bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',11,1,NULL,1),
                    ('u1','setting','example',12,0,'{"value":1}',1);
                INSERT INTO sync_changes(seq,user_id,server_revision,kind,item_key,deleted,payload_json,created_at) VALUES
                    (20,'u1',5,'task','TASK.AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA',0,'{"title":"old"}',1),
                    (22,'u1',9,'task','TASK.AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA',0,'{"title":"current"}',1),
                    (24,'u1',12,'setting','example',0,'{"value":1}',1);
                INSERT INTO sync_cursors(user_id,device_id,cursor,updated_at) VALUES('u1','old-device',12,1);
                INSERT INTO sync_counters(user_id,revision) VALUES('u1',12);
                """;
            await command.ExecuteNonQueryAsync();
        }
        var database = new Mosaic.Server.Data.Database(path);
        await new Mosaic.Server.Data.DatabaseMigrator(database, TimeProvider.System).ApplyAsync();
        await database.WriteAsync(async (connection, tx, ct) =>
        {
            await Mosaic.Server.Sync.V2State.EstablishBaselineAsync(connection, tx, "u1", "old-device", 2, ct);
            return true;
        }, CancellationToken.None);
        await using var verify = new SqliteConnection("Data Source=" + path);
        await verify.OpenAsync();
        var scalar = verify.CreateCommand();
        scalar.CommandText = "SELECT name FROM schema_migrations WHERE version=6 AND sha256=''";
        Assert.Equal("task_version_history", await scalar.ExecuteScalarAsync());
        scalar.CommandText = """
            SELECT group_concat(task_key || ':' || version || ':' || server_revision || ':' || deleted || ':' || COALESCE(payload_json,'null'), '|')
            FROM (SELECT * FROM sync_task_versions ORDER BY task_key)
            """;
        Assert.Equal("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa:1:9:0:{\"title\":\"current\"}|bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb:1:11:1:null", await scalar.ExecuteScalarAsync());
        scalar.CommandText = """
            SELECT group_concat(item_key || ':' || seq || ':' || server_revision || ':' || COALESCE(task_version,0), '|')
            FROM (SELECT * FROM sync_changes ORDER BY seq)
            """;
        Assert.Equal("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa:20:5:0|aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa:22:9:1|example:24:12:0", await scalar.ExecuteScalarAsync());
        scalar.CommandText = "SELECT cursor FROM sync_cursors WHERE user_id='u1' AND device_id='old-device'";
        Assert.Equal(12L, await scalar.ExecuteScalarAsync());
        scalar.CommandText = "SELECT task_version FROM sync_items WHERE kind='setting'";
        Assert.Equal(DBNull.Value, await scalar.ExecuteScalarAsync());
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

    [Fact]
    public async Task Sync_state_requires_authentication()
    {
        await using var server = await TestServerHost.StartAsync();
        var anonymous = await server.GetAsync("/v1/sync/state");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var body = JsonDocument.Parse(await anonymous.Content.ReadAsStringAsync());
        Assert.Equal("auth.required", body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Sync_state_returns_200_matching_epoch_ack_and_pull_cursor()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);

        // 基线由 capabilities 建立，state 必须回报同一 epoch（与 hello 帧同源）。
        var caps = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/capabilities", token));
        var epoch = caps.GetProperty("epoch").GetString()!;
        Assert.Matches("^[0-9a-f]{32}$", epoch);

        var id = Guid.NewGuid();
        var sent = await server.PostAsync("/v1/sync/changes",
            Command("task." + id, "00000000000040008000000000000081", 0, TaskPayload(id, "状态探针")), token);
        Assert.True(sent.StatusCode == HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
        using var receipt = JsonDocument.Parse(await sent.Content.ReadAsStringAsync());
        var ackCursor = receipt.RootElement.GetProperty("ackCursor").GetString();

        var response = await server.GetAsync("/v1/sync/state", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var state = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, state.RootElement.GetProperty("protocol").GetInt32());
        Assert.Equal(epoch, state.RootElement.GetProperty("epoch").GetString());
        Assert.Equal(ackCursor, state.RootElement.GetProperty("cursor").GetString());
        Assert.Equal(JsonValueKind.String, state.RootElement.GetProperty("lastChangeAtUtc").ValueKind);
        // 契约 1：不返回任何任务/附件 payload。
        Assert.DoesNotContain("状态探针", state.RootElement.GetRawText());
        Assert.DoesNotContain("payload", state.RootElement.GetRawText());

        // 契约 3：cursor 与 /v1/sync/pull 的最新值同源。
        var pull = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/pull?deviceId=desktop-state&cursor=0", token));
        Assert.Equal(pull.GetProperty("nextCursor").GetString(), state.RootElement.GetProperty("cursor").GetString());
    }

    [Fact]
    public async Task Sync_state_reports_empty_epoch_and_zero_cursor_for_fresh_account_without_creating_state()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);

        // 未调用 capabilities：不得凭空 provisioning sync_epochs（无副作用）。
        var response = await server.GetAsync("/v1/sync/state", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("", body.RootElement.GetProperty("epoch").GetString());
        Assert.Equal("0", body.RootElement.GetProperty("cursor").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("lastChangeAtUtc").ValueKind);
        Assert.Equal(0, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_epochs")));
    }

    [Fact]
    public async Task Sync_state_is_read_only_and_idempotent()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);
        var id = Guid.NewGuid();
        var sent = await server.PostAsync("/v1/sync/changes",
            Command("task." + id, "00000000000040008000000000000082", 0, TaskPayload(id)), token);
        Assert.True(sent.StatusCode == HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());

        var first = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/state", token));
        var second = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/state", token));
        Assert.Equal(first.GetProperty("epoch").GetString(), second.GetProperty("epoch").GetString());
        Assert.Equal(first.GetProperty("cursor").GetString(), second.GetProperty("cursor").GetString());
        Assert.Equal(first.GetProperty("lastChangeAtUtc").GetString(), second.GetProperty("lastChangeAtUtc").GetString());
        // 只读：不新增变更行、不推进 cursor。
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT COUNT(*) FROM sync_changes")));
        Assert.Equal(1, Convert.ToInt64(await ScalarAsync(server, "SELECT cursor FROM sync_epochs")));
    }

    [Fact]
    public async Task Sync_state_cursor_advances_after_each_committed_write()
    {
        await using var server = await TestServerHost.StartAsync();
        var token = TestServerHost.AccessToken((await server.RegisterAsync()).Session);

        var id = Guid.NewGuid();
        var first = await server.PostAsync("/v1/sync/changes",
            Command("task." + id, "00000000000040008000000000000083", 0, TaskPayload(id, "一")), token);
        Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var afterFirst = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/state", token));
        Assert.Equal("1", afterFirst.GetProperty("cursor").GetString());

        var second = await server.PostAsync("/v1/sync/changes",
            Command("task." + id, "00000000000040008000000000000084", 1, TaskPayload(id, "二", 2), clientRevision: 2), token);
        Assert.True(second.StatusCode == HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        var afterSecond = await TestServerHost.JsonAsync(await server.GetAsync("/v1/sync/state", token));
        Assert.Equal("2", afterSecond.GetProperty("cursor").GetString());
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

    private static async Task ExecuteSqlAsync(TestServerHost server, string text, params (string Name, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection("Data Source=" + server.Options.DatabasePath);
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = text;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }
}
