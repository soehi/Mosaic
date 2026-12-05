using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Health;

namespace Mosaic.Server.Tests;

public sealed class SyncStreamTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Capabilities_advertise_stream_and_stream_requires_valid_bearer()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);

        var capabilities = await TestServerHost.JsonAsync(await host.GetAsync("/v1/sync/capabilities", token));
        Assert.Contains("stream", capabilities.GetProperty("features").EnumerateArray().Select(feature => feature.GetString()));

        var anonymous = await host.GetAsync("/v1/sync/stream");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var plain = await host.GetAsync("/v1/sync/stream", token);
        Assert.Equal((HttpStatusCode)426, plain.StatusCode);

        var invalid = await host.GetAsync("/v1/sync/stream", "not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
    }

    [Fact]
    public async Task Hello_reports_protocol_epoch_cursor_features_and_server_version()
    {
        await using var host = await StartAsync();
        var session = (await host.RegisterAsync()).Session;
        var token = TestServerHost.AccessToken(session);
        var capabilities = await TestServerHost.JsonAsync(await host.GetAsync("/v1/sync/capabilities", token));

        using var socket = await ConnectAsync(host, token);
        var hello = await ReceiveTypeAsync(socket, "hello", Timeout);

        Assert.Equal("hello", hello.GetProperty("type").GetString());
        Assert.Equal(1, hello.GetProperty("protocol").GetInt32());
        Assert.Equal(capabilities.GetProperty("epoch").GetString(), hello.GetProperty("epoch").GetString());
        Assert.False(string.IsNullOrEmpty(hello.GetProperty("epoch").GetString()));
        Assert.Equal(0, hello.GetProperty("cursor").GetInt64());
        Assert.Equal(["stream"], hello.GetProperty("features").EnumerateArray().Select(feature => feature.GetString()).ToArray());
        Assert.Equal(HealthEndpoints.Version, hello.GetProperty("serverVersion").GetString());

        await CloseAsync(socket);
    }

    [Fact]
    public async Task Committed_v2_command_broadcasts_change_to_every_account_connection()
    {
        await using var host = await StartAsync();
        var session = (await host.RegisterAsync()).Session;
        var token = TestServerHost.AccessToken(session);
        var otherToken = TestServerHost.AccessToken((await host.RegisterAsync()).Session);

        using var first = await ConnectAsync(host, token);
        using var second = await ConnectAsync(host, token);
        using var foreign = await ConnectAsync(host, otherToken);
        Assert.Equal("hello", (await ReceiveTypeAsync(first, "hello", Timeout)).GetProperty("type").GetString());
        Assert.Equal("hello", (await ReceiveTypeAsync(second, "hello", Timeout)).GetProperty("type").GetString());
        Assert.Equal("hello", (await ReceiveTypeAsync(foreign, "hello", Timeout)).GetProperty("type").GetString());

        var id = Guid.NewGuid();
        var key = "task." + id;
        var response = await host.PostAsync("/v1/sync/changes", Command(key, Guid.NewGuid().ToString("N"), 0, TaskPayload(id), "android-a"), token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        foreach (var socket in new[] { first, second })
        {
            var change = await ReceiveTypeAsync(socket, "change", Timeout);
            Assert.Equal("change", change.GetProperty("type").GetString());
            Assert.False(string.IsNullOrEmpty(change.GetProperty("epoch").GetString()));
            Assert.Equal(1, change.GetProperty("cursor").GetInt64());
            Assert.Contains(id.ToString(), change.GetProperty("keys").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal("android-a", change.GetProperty("originDeviceId").GetString());
            Assert.True(DateTimeOffset.TryParse(change.GetProperty("at").GetString(), out var at));
            Assert.Equal(TimeSpan.Zero, at.Offset);
        }

        await ExpectSilenceAsync(foreign, TimeSpan.FromMilliseconds(500));
        await CloseAsync(first);
        await CloseAsync(second);
        await CloseAsync(foreign);
    }

    [Fact]
    public async Task Replayed_and_unchanged_commands_do_not_broadcast()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        var id = Guid.NewGuid();
        var key = "task." + id;
        var operationId = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("/v1/sync/changes", Command(key, operationId, 0, TaskPayload(id)), token)).StatusCode);
        await ReceiveTypeAsync(socket, "change", Timeout);

        Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("/v1/sync/changes", Command(key, operationId, 0, TaskPayload(id)), token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("/v1/sync/changes", Command(key, Guid.NewGuid().ToString("N"), 1, TaskPayload(id)), token)).StatusCode);

        await ExpectSilenceAsync(socket, TimeSpan.FromMilliseconds(500));
        await CloseAsync(socket);
    }

    [Fact]
    public async Task Fifth_concurrent_connection_is_refused_with_429_before_upgrade()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        var otherToken = TestServerHost.AccessToken((await host.RegisterAsync()).Session);

        var sockets = new List<ClientWebSocket>();
        try
        {
            for (var index = 0; index < 4; index++)
            {
                var socket = await ConnectAsync(host, token);
                sockets.Add(socket);
                Assert.Equal("hello", (await ReceiveTypeAsync(socket, "hello", Timeout)).GetProperty("type").GetString());
            }

            var request = UpgradeRequest(token);
            using var response = await host.Client.SendAsync(request);
            Assert.Equal((HttpStatusCode)429, response.StatusCode);
            Assert.Equal("5", Assert.Single(response.Headers.GetValues("Retry-After")));

            using var other = await ConnectAsync(host, otherToken);
            Assert.Equal("hello", (await ReceiveTypeAsync(other, "hello", Timeout)).GetProperty("type").GetString());
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }
    }

    [Fact]
    public async Task Idle_connection_closes_with_1001_after_configured_timeout()
    {
        await using var host = await StartAsync(heartbeatSeconds: 1, idleSeconds: 1);
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        var result = await ReceiveCloseAsync(socket, TimeSpan.FromSeconds(5));
        Assert.Equal((WebSocketCloseStatus)1001, result.CloseStatus);
    }

    [Fact]
    public async Task Revoked_session_closes_with_4001()
    {
        await using var host = await StartAsync(heartbeatSeconds: 1, idleSeconds: 30);
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        var revoked = await host.PostAsync("/v1/auth/sessions/revoke-all", new { keepCurrent = false }, token);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        var result = await ReceiveCloseAsync(socket, TimeSpan.FromSeconds(5));
        Assert.Equal((WebSocketCloseStatus)4001, result.CloseStatus);
    }

    [Fact]
    public async Task Ping_accepts_pong_and_unknown_message_returns_error_frame()
    {
        await using var host = await StartAsync(heartbeatSeconds: 1, idleSeconds: 30);
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        var ping = await ReceiveTypeAsync(socket, "ping", TimeSpan.FromSeconds(5));
        Assert.True(DateTimeOffset.TryParse(ping.GetProperty("at").GetString(), out _));
        await SendAsync(socket, "{\"type\":\"pong\"}");
        await SendAsync(socket, "{\"type\":\"made-up\"}");

        var error = await ReceiveTypeAsync(socket, "error", TimeSpan.FromSeconds(5));
        Assert.Equal("sync.stream_unknown_message", error.GetProperty("code").GetString());
        await CloseAsync(socket);
    }

    [Fact]
    public async Task Legacy_import_broadcasts_change_with_imported_keys()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        Assert.Equal("hello", (await ReceiveTypeAsync(socket, "hello", Timeout)).GetProperty("type").GetString());

        var taskId = Guid.NewGuid();
        var key = "task." + taskId;
        var put = await host.PutAsync("/v1/backups", new
        {
            deviceId = "desktop-legacy",
            items = new[] { new { kind = "task", key, revision = 1, payload = TaskPayload(taskId, "迁移广播") } },
        }, token);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var archiveId = putBody.RootElement.GetProperty("details").GetProperty("archiveId").GetString()!;

        var import = await host.PostAsync($"/v1/sync/migrations/legacy-backups/{archiveId}/import", null, token);
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);

        var change = await ReceiveTypeAsync(socket, "change", Timeout);
        Assert.Equal(1, change.GetProperty("cursor").GetInt64());
        Assert.Contains(taskId.ToString(), change.GetProperty("keys").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("desktop-legacy", change.GetProperty("originDeviceId").GetString());
        await CloseAsync(socket);
    }

    [Fact]
    public async Task Attachment_upload_broadcasts_owning_task_key()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var device1 = await ConnectAsync(host, token);
        using var device2 = await ConnectAsync(host, token);
        await ReceiveTypeAsync(device1, "hello", Timeout);
        await ReceiveTypeAsync(device2, "hello", Timeout);

        var attachmentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, 2048).Select(index => (byte)(index % 101)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        using var upload = await AttachmentTests.PutAttachmentAsync(
            host, token, attachmentId, taskId, "会议纪要.bin", bytes, hash);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        foreach (var socket in new[] { device1, device2 })
        {
            var change = await ReceiveTypeAsync(socket, "change", Timeout);
            var keys = change.GetProperty("keys").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal([taskId.ToString("D")], keys);
            Assert.DoesNotContain(attachmentId.ToString("D"), keys);
            Assert.DoesNotContain(attachmentId.ToString("N"), keys);
            Assert.Equal(0, change.GetProperty("cursor").GetInt64());
            Assert.Equal(string.Empty, change.GetProperty("originDeviceId").GetString());
        }
    }

    [Fact]
    public async Task Backup_restore_broadcasts_full_change_with_empty_keys()
    {
        await using var host = await StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var userId = session.GetProperty("user").GetProperty("id").GetString()!;
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        await SeedLegacyBackupAsync(host, userId, "legacy-stream");
        var restore = await host.PostAsync("/v1/backups/legacy-stream/restore", null, token);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);

        var change = await ReceiveTypeAsync(socket, "change", Timeout);
        Assert.Equal("change", change.GetProperty("type").GetString());
        Assert.Equal(0, change.GetProperty("keys").GetArrayLength());
        Assert.Equal(0, change.GetProperty("cursor").GetInt64());
        Assert.Equal(string.Empty, change.GetProperty("originDeviceId").GetString());
        Assert.False(string.IsNullOrEmpty(change.GetProperty("epoch").GetString()));
    }

    [Fact]
    public async Task V2_attachment_command_broadcasts_task_key_once()
    {
        await using var host = await StartAsync();
        var token = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        await ReceiveTypeAsync(socket, "hello", Timeout);

        var attachmentGuid = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, 1024).Select(index => (byte)(index % 89)).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        using var upload = await AttachmentTests.PutAttachmentAsync(host, token, attachmentGuid, taskId, "photo.bin", bytes, hash);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var staged = await ReceiveTypeAsync(socket, "change", Timeout);
        Assert.Equal([taskId.ToString("D")], staged.GetProperty("keys").EnumerateArray().Select(item => item.GetString()).ToArray());

        var payload = new
        {
            id = taskId.ToString(), title = "带附件任务", notes = "", isCompleted = false,
            createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z", revision = 1,
            completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
            attachments = new object[]
            {
                new { id = attachmentGuid.ToString("D"), taskId = taskId.ToString(), fileName = "photo.bin", sizeBytes = bytes.Length, sha256 = hash, addedAtUtc = "2026-01-01T00:00:00Z" },
            },
        };
        var operationId = Guid.NewGuid().ToString("N");
        var command = new
        {
            protocol = 2, deviceId = "android-b", kind = "task", key = "task." + taskId,
            payload, deleted = false, baseServerRevision = 0L, clientRevision = 1L,
            clientOperationId = operationId, idempotencyKey = operationId, baseProof = (object?)null,
            attachments = new object[]
            {
                new
                {
                    id = attachmentGuid.ToString("N"), baseServerRevision = 0L, deleted = false,
                    payload = new { fileName = "photo.bin", sizeBytes = bytes.Length, sha256 = hash, addedAtUtc = "2026-01-01T00:00:00Z" },
                },
            },
        };
        using var response = await host.PostAsync("/v1/sync/changes", command, token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var change = await ReceiveTypeAsync(socket, "change", Timeout);
        var keys = change.GetProperty("keys").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal([taskId.ToString("D")], keys);
        Assert.DoesNotContain(attachmentGuid.ToString("D"), keys);
        Assert.DoesNotContain(attachmentGuid.ToString("N"), keys);
        Assert.Equal(1, change.GetProperty("cursor").GetInt64());
        Assert.Equal("android-b", change.GetProperty("originDeviceId").GetString());
    }

    [Fact]
    public async Task Cross_account_never_receives_attachment_or_restore_changes()
    {
        await using var host = await StartAsync();
        var (_, _, session) = await host.RegisterAsync();
        var token = TestServerHost.AccessToken(session);
        var userId = session.GetProperty("user").GetProperty("id").GetString()!;
        var foreignToken = TestServerHost.AccessToken((await host.RegisterAsync()).Session);
        using var socket = await ConnectAsync(host, token);
        using var foreign = await ConnectAsync(host, foreignToken);
        await ReceiveTypeAsync(socket, "hello", Timeout);
        await ReceiveTypeAsync(foreign, "hello", Timeout);

        var attachmentId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var bytes = Enumerable.Range(0, 512).Select(index => (byte)(index % 71)).ToArray();
        using var upload = await AttachmentTests.PutAttachmentAsync(
            host, token, attachmentId, taskId, "isolation.bin", bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        await ReceiveTypeAsync(socket, "change", Timeout);
        await ExpectSilenceAsync(foreign, TimeSpan.FromMilliseconds(500));

        // Cancelling a ReceiveAsync aborts the socket; use a fresh listener for the
        // restore window so both isolation checks observe a live connection.
        using var foreignForRestore = await ConnectAsync(host, foreignToken);
        await ReceiveTypeAsync(foreignForRestore, "hello", Timeout);
        await SeedLegacyBackupAsync(host, userId, "legacy-isolation");
        Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("/v1/backups/legacy-isolation/restore", null, token)).StatusCode);
        await ReceiveTypeAsync(socket, "change", Timeout);
        await ExpectSilenceAsync(foreignForRestore, TimeSpan.FromMilliseconds(500));
    }

    private static Task<TestServerHost> StartAsync(int heartbeatSeconds = 30, int idleSeconds = 60) =>
        TestServerHost.StartAsync(options =>
        {
            options.SyncStreamHeartbeatSeconds = heartbeatSeconds;
            options.SyncStreamIdleTimeoutSeconds = idleSeconds;
        });

    private static async Task<ClientWebSocket> ConnectAsync(TestServerHost host, string token)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        var baseUri = host.Client.BaseAddress ?? throw new InvalidOperationException("测试主机没有基地址。");
        var builder = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme == "https" ? "wss" : "ws",
            Path = "/v1/sync/stream",
            Query = string.Empty,
        };
        using var timeout = new CancellationTokenSource(Timeout);
        await socket.ConnectAsync(builder.Uri, timeout.Token);
        return socket;
    }

    private static HttpRequestMessage UpgradeRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/v1/sync/stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Add("Upgrade", "websocket");
        request.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        request.Headers.Add("Sec-WebSocket-Version", "13");
        return request;
    }

    private static async Task<JsonElement> ReceiveTypeAsync(ClientWebSocket socket, string type, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var frame = await ReceiveJsonAsync(socket, deadline - DateTime.UtcNow);
            if (frame.GetProperty("type").GetString() == type) return frame;
        }

        throw new TimeoutException($"未收到 {type} 帧。");
    }

    private static async Task<JsonElement> ReceiveJsonAsync(ClientWebSocket socket, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellation.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException($"连接提前关闭：{result.CloseStatus} {result.CloseStatusDescription}");
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            using var document = JsonDocument.Parse(message.ToArray());
            return document.RootElement.Clone();
        }
    }

    private static async Task<WebSocketReceiveResult> ReceiveCloseAsync(ClientWebSocket socket, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellation.Token);
            if (result.MessageType == WebSocketMessageType.Close) return result;
        }
    }

    private static async Task ExpectSilenceAsync(ClientWebSocket socket, TimeSpan window)
    {
        using var cancellation = new CancellationTokenSource(window);
        var buffer = new byte[16 * 1024];
        try
        {
            var result = await socket.ReceiveAsync(buffer, cancellation.Token);
            if (result.MessageType == WebSocketMessageType.Close) return;
            throw new InvalidOperationException("本应没有帧，却收到了实时同步帧。");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, string text)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token);
    }

    private static async Task CloseAsync(ClientWebSocket socket)
    {
        if (socket.State != WebSocketState.Open) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
        }
        catch (WebSocketException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static object TaskPayload(Guid id, string title = "任务") => new
    {
        id = id.ToString(), title, notes = "", isCompleted = false,
        createdAtUtc = "2026-01-01T00:00:00Z", updatedAtUtc = "2026-01-01T00:00:00Z",
        revision = 1, completedAtUtc = (string?)null, archivedAtUtc = (string?)null, restoredAtUtc = (string?)null,
        attachments = Array.Empty<object>(),
    };

    private static object Command(string key, string operationId, long baseRevision, object payload, string deviceId = "desktop-a") => new
    {
        protocol = 2,
        deviceId,
        kind = "task",
        key,
        payload,
        deleted = false,
        baseServerRevision = baseRevision,
        clientRevision = 1,
        clientOperationId = operationId,
        idempotencyKey = operationId,
        baseProof = (object?)null,
        attachments = Array.Empty<object>(),
    };

    private static async Task SeedLegacyBackupAsync(TestServerHost host, string userId, string snapshotId)
    {
        const string payloadJson = "{\"done\":false,\"title\":\"写周报\"}";
        var content = "{\"items\":[{\"kind\":\"task\",\"key\":\"task-1\",\"revision\":1,\"payload\":" + payloadJson + "}]}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        await using var connection = new SqliteConnection("Data Source=" + host.Options.DatabasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO backups(id,user_id,device_id,content_sha256,created_at,size_bytes,item_count,server_revision,sync_cursor)
            VALUES($id,$user,'desktop-old',$hash,1700000000,$size,1,0,0);
            INSERT INTO backup_items(id,backup_id,kind,item_key,payload_json,revision)
            VALUES($item,$id,'task','task-1',$payload,1);
            """;
        command.Parameters.AddWithValue("$id", snapshotId);
        command.Parameters.AddWithValue("$user", userId);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$size", Encoding.UTF8.GetByteCount(content));
        command.Parameters.AddWithValue("$item", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$payload", payloadJson);
        await command.ExecuteNonQueryAsync();
    }
}