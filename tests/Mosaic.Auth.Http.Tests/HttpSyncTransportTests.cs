using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Mosaic.Sync.Contracts;
using Mosaic.Sync.Http;

namespace Mosaic.Auth.Http.Tests;

public sealed class HttpSyncTransportTests
{
    private static readonly Uri Server = new("http://127.0.0.1/");
    private static (HttpSyncTransport Transport, StubHandler Handler) Transport(bool reachable = true)
    {
        var handler = new StubHandler(reachable);
        return (new HttpSyncTransport(new HttpClient(handler)), handler);
    }

    internal sealed class StubHandler(bool reachable) : HttpMessageHandler
    {
        public int StatusCode { get; set; } = 200;
        public string? ErrorBody { get; set; }
        public string? CapabilitiesBody { get; set; }
        public string? ItemBody { get; set; }
        public Exception? Throw { get; set; }
        public string? Method { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }
        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!reachable) throw new HttpRequestException("offline");
            if (Throw is not null) throw Throw;
            Method = request.Method.Method;
            Path = request.RequestUri!.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var json = Path switch
            {
                "/v1/sync/capabilities" => CapabilitiesBody ?? """{"protocol":2,"minClientProtocol":2,"epoch":"0123456789abcdef0123456789abcdef","migrationState":"ready","features":["commands","reconcile"],"legacyWritesAccepted":false,"serverVersion":"0.1.2"}""",
                "/v1/sync/changes" => """{"protocol":2,"outcome":"applied","replayed":false,"receipt":{"operationId":"0000000000004000800000000000000a","requestSha256":"abc","outcome":"applied","serverRevision":2,"cursor":"3","ackCursor":"3","change":{"seq":3,"serverRevision":2,"kind":"task","key":"k"},"changes":[]},"cursor":"3","ackCursor":"3","changes":[],"change":null,"epoch":"0123456789abcdef0123456789abcdef"}""",
                "/v1/sync/commands/operation-1" => """{"found":true,"receipt":{"operationId":"operation-1","requestSha256":"abc","outcome":"applied","serverRevision":2,"cursor":"3","ackCursor":"3","change":null,"changes":[]}}""",
                "/v1/sync/migrations/conflicts" => """{"items":[{"kind":"task","key":"task.k","baseServerRevision":3,"current":{"kind":"task","key":"task.k","serverRevision":4,"deleted":false,"payload":{"id":"k","title":"t"},"attachments":[],"taskVersion":2},"source":"legacy","provenance":"archive-1","conflictId":"conflict-1","localIntent":{"title":"local"},"localClientRevision":2}]}""",
                "/v1/sync/pull" => """{"protocol":2,"epoch":"0123456789abcdef0123456789abcdef","changes":[],"nextCursor":"3","hasMore":false,"floor":"0","snapshotId":null}""",
                "/v1/sync/snapshots" or "/v1/sync/snapshots/snap-1" => """{"protocol":2,"format":"mosaic-sync-snapshot-v2","snapshotId":"snap-1","sequence":1,"epoch":"0123456789abcdef0123456789abcdef","floor":"0","cursor":"3","contentSha256":"abc","items":[],"pendingConflictCount":0}""",
                _ when Path!.StartsWith("/v1/sync/items/task/", StringComparison.Ordinal) => ItemBody ?? "{}",
                _ => "{}",
            };
            if (StatusCode != 200)
                return new HttpResponseMessage((System.Net.HttpStatusCode)StatusCode) { Content = new StringContent(ErrorBody ?? "{}") };
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    [Fact]
    public async Task Capabilities_reads_protocol_and_epoch()
    {
        var (transport, handler) = Transport();
        var result = await transport.CapabilitiesAsync(new(Server), "access", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, result.Value.Protocol);
        Assert.Equal("ready", result.Value.MigrationState);
        Assert.Equal("/v1/sync/capabilities", handler.Path);
        Assert.Equal("Bearer access", handler.Authorization);
    }

    [Fact]
    public async Task Command_uses_flat_wire_and_reads_receipt()
    {
        var (transport, handler) = Transport();
        var command = new SyncCommand(2, "desktop-a", "task", "k", null, false, 1, 2,
            "operation-1", "idem-1", null, []);
        var result = await transport.SendCommandAsync(new(Server), "access", "desktop-a", command, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("applied", result.Value.Outcome);
        Assert.Equal("3", result.Value.Receipt.Cursor);
        Assert.Equal("POST", handler.Method);
        Assert.Equal("/v1/sync/changes", handler.Path);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(2, body.RootElement.GetProperty("protocol").GetInt32());
        Assert.Equal("operation-1", body.RootElement.GetProperty("clientOperationId").GetString());
        Assert.Equal("idem-1", body.RootElement.GetProperty("idempotencyKey").GetString());
    }

    [Fact]
    public async Task Receipt_pull_and_snapshot_use_contract_paths()
    {
        var (transport, _) = Transport();
        var endpoint = new ServerEndpoint(Server);
        Assert.Equal("operation-1", (await transport.GetReceiptAsync(endpoint, "access", "operation-1", CancellationToken.None)).Value.OperationId);
        Assert.Equal(3L, (await transport.PullAsync(endpoint, "access", "desktop-a", "0", "0123456789abcdef0123456789abcdef", 200, CancellationToken.None)).Value.NextCursor);
        Assert.Equal("snap-1", (await transport.CreateSnapshotAsync(endpoint, "access", "desktop-a", CancellationToken.None)).Value.SnapshotId);
        Assert.Equal("snap-1", (await transport.DownloadSnapshotAsync(endpoint, "access", "snap-1", CancellationToken.None)).Value.SnapshotId);
    }

    [Fact]
    public async Task Error_response_without_details_does_not_throw()
    {
        var (transport, handler) = Transport();
        handler.StatusCode = 409;
        handler.ErrorBody = """{"code":"sync.migration_conflict","message":"候选未处理","traceId":"trace-1"}""";
        var result = await transport.CapabilitiesAsync(new(Server), "access", CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal("sync.migration_conflict", result.Error!.Code);
        Assert.Equal("候选未处理", result.Error.Message);
    }

    [Fact]
    public async Task Flat_snapshot_without_attachments_parses()
    {
        var (transport, _) = Transport();
        var result = await transport.CreateSnapshotAsync(new(Server), "access", "desktop-a", CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("snap-1", result.Value.SnapshotId);
        Assert.Empty(result.Value.Items);
        Assert.Empty(result.Value.Attachments);
    }

    [Fact]
    public async Task Migration_conflicts_use_the_contract_path_and_fields()
    {
        var (transport, handler) = Transport();
        var result = await transport.GetMigrationConflictsAsync(new(Server), "access", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("GET", handler.Method);
        Assert.Equal("/v1/sync/migrations/conflicts", handler.Path);
        var conflict = Assert.Single(result.Value);
        Assert.Equal("task", conflict.Kind);
        Assert.Equal("task.k", conflict.Key);
        Assert.Equal(3, conflict.BaseServerRevision);
        Assert.Equal("conflict-1", conflict.ConflictId);
        Assert.Equal("legacy", conflict.Source);
        Assert.Equal("archive-1", conflict.Provenance);
        Assert.Equal(2, conflict.LocalClientRevision);
        Assert.Equal("local", conflict.LocalIntent!.Value.GetProperty("title").GetString());
        Assert.Equal(4, conflict.Current!.ServerRevision);
        // 服务端仍可能返回旧字段 taskVersion；客户端模型已删除该字段，解析必须忽略它。
    }

    [Fact]
    public async Task Unknown_task_version_in_item_response_is_ignored()
    {
        var (transport, handler) = Transport();
        var id = Guid.NewGuid();
        handler.ItemBody = $$"""
            {"item":{"kind":"task","key":"task.{{id:D}}","serverRevision":7,"deleted":false,
             "payload":{"id":"{{id:D}}","title":"t"},"attachments":[],"taskVersion":9},
             "epoch":"0123456789abcdef0123456789abcdef"}
            """;

        var result = await transport.GetTaskAsync(new(Server), "access", id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(7, result.Value.Item.ServerRevision);
        // N21：请求不再带 ?version=，未知 taskVersion 字段被反序列化忽略。
        Assert.Equal($"/v1/sync/items/task/task.{id:D}", handler.Path);
    }

    [Fact]
    public async Task Server_error_is_reported_as_an_unknown_outcome()
    {
        var (transport, handler) = Transport();
        handler.StatusCode = 503;
        handler.ErrorBody = "<html>bad gateway</html>";
        var command = new SyncCommand(2, "desktop-a", "task", "k", null, false, 1, 2, "operation-1", "idem-1", null, []);
        var result = await transport.SendCommandAsync(new(Server), "access", "desktop-a", command, CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.ServerUnavailable, result.Error!.Code);
    }

    [Fact]
    public async Task Timeout_without_cancellation_is_reported_as_an_unknown_outcome()
    {
        var (transport, handler) = Transport();
        handler.Throw = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30s elapsing.");
        var result = await transport.CapabilitiesAsync(new(Server), "access", CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.RequestTimeout, result.Error!.Code);
    }

    [Fact]
    public async Task Unreachable_server_reports_network_unavailable()
    {
        var (transport, _) = Transport(reachable: false);
        var result = await transport.CapabilitiesAsync(new(Server), "access", CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.NetworkUnavailable, result.Error!.Code);
    }
}

/// <summary>N8：sync.stream 的握手鉴权、帧解析、ping/pong 与关闭码。</summary>
public sealed class SyncStreamClientTests
{
    [Fact]
    public async Task Connect_sends_bearer_parses_hello_and_change_and_reports_close_code()
    {
        await using var server = new StreamLoopbackServer
        {
            Handler = async socket =>
            {
                await SendAsync(socket, """{"type":"hello","protocol":1,"epoch":"epoch-1","cursor":7,"features":["stream"],"serverVersion":"0.1.10"}""");
                await SendAsync(socket, """{"type":"change","epoch":"epoch-1","cursor":8,"keys":["task.task.1"],"originDeviceId":"phone","at":"2026-12-05T01:02:03Z"}""");
                await socket.CloseOutputAsync((WebSocketCloseStatus)4002, "unsupported", CancellationToken.None);
                await DrainCloseAsync(socket);
            },
        };
        var client = new SyncStreamClient();
        var connected = await client.ConnectAsync(new(server.BaseUri), "access", CancellationToken.None);

        Assert.True(connected.IsSuccess, connected.Error?.Message);
        await using var connection = connected.Value;
        var hello = Assert.IsType<SyncStreamFrame.Hello>(await connection.ReceiveAsync());
        Assert.Equal(1, hello.Protocol);
        Assert.Equal("epoch-1", hello.Epoch);
        Assert.Equal(7, hello.Cursor);
        Assert.Equal(["stream"], hello.Features);
        Assert.Equal("0.1.10", hello.ServerVersion);

        var change = Assert.IsType<SyncStreamFrame.Change>(await connection.ReceiveAsync());
        Assert.Equal("epoch-1", change.Epoch);
        Assert.Equal(8, change.Cursor);
        Assert.Equal("phone", change.OriginDeviceId);
        Assert.Equal(["task.task.1"], change.Keys);

        Assert.Null(await connection.ReceiveAsync());
        Assert.Equal(4002, connection.CloseCode);
        Assert.Equal("Bearer access", server.Authorization);
    }

    [Fact]
    public async Task Ping_is_answered_with_pong()
    {
        var pong = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new StreamLoopbackServer
        {
            Handler = async socket =>
            {
                await SendAsync(socket, """{"type":"ping","at":"2026-12-05T01:02:03Z"}""");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var buffer = new byte[256];
                var received = await socket.ReceiveAsync(buffer, timeout.Token);
                pong.TrySetResult(Encoding.UTF8.GetString(buffer, 0, received.Count));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            },
        };
        var connected = await new SyncStreamClient().ConnectAsync(new(server.BaseUri), "access", CancellationToken.None);
        Assert.True(connected.IsSuccess, connected.Error?.Message);
        await using var connection = connected.Value;

        var receive = connection.ReceiveAsync().AsTask();
        Assert.Equal("""{"type":"pong"}""", await pong.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(await receive);
    }

    [Fact]
    public async Task Unreachable_endpoint_reports_network_unavailable()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var result = await new SyncStreamClient().ConnectAsync(new(new Uri($"http://127.0.0.1:{port}/")), "access", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(SyncErrorCodes.NetworkUnavailable, result.Error!.Code);
    }

    [Fact]
    public void Stream_uri_maps_http_scheme_and_appends_contract_path()
    {
        var https = SyncStreamClient.StreamUri(new Uri("https://sync.example.com/prefix/"));
        Assert.Equal("wss", https.Scheme);
        Assert.EndsWith("/prefix/v1/sync/stream", https.AbsolutePath);

        var http = SyncStreamClient.StreamUri(new Uri("http://127.0.0.1:8080/"));
        Assert.Equal("ws", http.Scheme);
        Assert.Equal("/v1/sync/stream", http.AbsolutePath);
    }

    [Fact]
    public async Task Supports_stream_reflects_capabilities_features()
    {
        var (transport, handler) = Factory();
        handler.CapabilitiesBody = """{"protocol":2,"minClientProtocol":2,"epoch":"e","migrationState":"ready","features":["commands","stream"],"legacyWritesAccepted":false,"serverVersion":"0.1.10"}""";
        var supported = await transport.SupportsStreamAsync(new(new Uri("http://127.0.0.1/")), "access", CancellationToken.None);
        Assert.True(supported.IsSuccess);
        Assert.True(supported.Value);

        var (legacy, _) = Factory();
        var notSupported = await legacy.SupportsStreamAsync(new(new Uri("http://127.0.0.1/")), "access", CancellationToken.None);
        Assert.True(notSupported.IsSuccess);
        Assert.False(notSupported.Value);
    }

    private static (HttpSyncTransport Transport, HttpSyncTransportTests.StubHandler Handler) Factory()
    {
        var handler = new HttpSyncTransportTests.StubHandler(reachable: true);
        return (new HttpSyncTransport(new HttpClient(handler)), handler);
    }

    private static Task SendAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

    private static async Task DrainCloseAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var buffer = new byte[256];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close) return;
            }
        }
        catch (Exception)
        {
            // 测试收尾：客户端关闭帧未必到达。
        }
    }
}

/// <summary>HttpListener 上的最小 WebSocket 服务端，用来走真实升级握手。</summary>
internal sealed class StreamLoopbackServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> _sessions = [];
    private readonly Task _loop;

    public StreamLoopbackServer()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = Task.Run(AcceptAsync);
    }

    public int Port { get; }
    public Uri BaseUri => new($"http://127.0.0.1:{Port}/");
    public string? Authorization { get; private set; }
    public Task Connected => _connected.Task;
    public Func<WebSocket, Task>? Handler { get; set; }

    private async Task AcceptAsync()
    {
        while (!_stopped.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }

            if (!context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
                continue;
            }
            Authorization = context.Request.Headers["Authorization"];
            WebSocket socket;
            try { socket = (await context.AcceptWebSocketAsync(null)).WebSocket; }
            catch (Exception) { context.Response.Abort(); continue; }
            _connected.TrySetResult();

            var handler = Handler;
            var session = Task.Run(async () =>
            {
                try { if (handler is not null) await handler(socket); }
                catch (Exception) { }
                finally { socket.Dispose(); }
            });
            lock (_sessions) _sessions.Add(session);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopped.Cancel();
        try { _listener.Stop(); } catch (ObjectDisposedException) { }
        try { await _loop; } catch (Exception) { }
        Task[] sessions;
        lock (_sessions) sessions = [.. _sessions];
        foreach (var session in sessions)
        {
            try { await session.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
        _listener.Close();
        _stopped.Dispose();
    }
}
