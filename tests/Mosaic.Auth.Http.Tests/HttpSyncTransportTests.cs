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

    private sealed class StubHandler(bool reachable) : HttpMessageHandler
    {
        public int StatusCode { get; set; } = 200;
        public string? ErrorBody { get; set; }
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
                "/v1/sync/capabilities" => """{"protocol":2,"minClientProtocol":2,"epoch":"0123456789abcdef0123456789abcdef","migrationState":"ready","features":["commands","reconcile"],"legacyWritesAccepted":false,"serverVersion":"0.1.2"}""",
                "/v1/sync/changes" => """{"protocol":2,"outcome":"applied","replayed":false,"receipt":{"operationId":"0000000000004000800000000000000a","requestSha256":"abc","outcome":"applied","serverRevision":2,"cursor":"3","ackCursor":"3","change":{"seq":3,"serverRevision":2,"kind":"task","key":"k"},"changes":[]},"cursor":"3","ackCursor":"3","changes":[],"change":null,"epoch":"0123456789abcdef0123456789abcdef"}""",
                "/v1/sync/commands/operation-1" => """{"found":true,"receipt":{"operationId":"operation-1","requestSha256":"abc","outcome":"applied","serverRevision":2,"cursor":"3","ackCursor":"3","change":null,"changes":[]}}""",
                "/v1/sync/migrations/conflicts" => """{"items":[{"kind":"task","key":"task.k","baseServerRevision":3,"current":{"kind":"task","key":"task.k","serverRevision":4,"deleted":false,"payload":{"id":"k","title":"t"},"attachments":[],"taskVersion":2},"source":"legacy","provenance":"archive-1","conflictId":"conflict-1","localIntent":{"title":"local"},"localClientRevision":2}]}""",
                "/v1/sync/pull" => """{"protocol":2,"epoch":"0123456789abcdef0123456789abcdef","changes":[],"nextCursor":"3","hasMore":false,"floor":"0","snapshotId":null}""",
                "/v1/sync/snapshots" or "/v1/sync/snapshots/snap-1" => """{"protocol":2,"format":"mosaic-sync-snapshot-v2","snapshotId":"snap-1","sequence":1,"epoch":"0123456789abcdef0123456789abcdef","floor":"0","cursor":"3","contentSha256":"abc","items":[],"pendingConflictCount":0}""",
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
        Assert.Equal(2, conflict.Current.TaskVersion);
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
