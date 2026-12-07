using System.Text.Json;
using Mosaic.Server.Auth;
using Mosaic.Server.Health;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

public static class SyncEndpoints
{
    public static void MapSyncEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/v1/sync/capabilities", async (HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var state = await sync.CapabilitiesAsync(user.Id, token).ConfigureAwait(false);
            return Results.Ok(new
            {
                protocol = 2, minClientProtocol = 2, epoch = state.Epoch,
                migrationState = SyncService.MigrationStateForWire(state.MigrationState),
                migrationStateDetail = state.MigrationState,
                // N21：任务版本历史已移除；taskVersions 能力与 GET ?version=N 端点都不再提供。
                features = new[] { "commands", "reconcile", "materializedSnapshots", "attachmentVersions", "legacyRead", "stream" },
                legacyWritesAccepted = false, serverVersion = HealthEndpoints.Version,
            });
        });

        // N24：离线端上线时的轻量待同步标记。只回 epoch/cursor/最后变更时间，不返回任何
        // 任务/附件 payload，不建快照；单次元数据读取，与 pull/回执 cursor 同源（sync_epochs.cursor）。
        app.MapGet("/v1/sync/state", async (HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var state = await sync.StateAsync(user.Id, token).ConfigureAwait(false);
            return Results.Ok(new
            {
                protocol = 2,
                epoch = state.Epoch,
                cursor = state.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                lastChangeAtUtc = state.LastChangeAtUtc,
            });
        });

        // Live change notification: the socket carries only epoch/cursor/keys hints and
        // every write still goes through the HTTP command and pull endpoints.
        app.MapGet("/v1/sync/stream", async (HttpContext http, SessionService sessions, SyncService sync, SyncStreamHub stream, CancellationToken token) =>
        {
            var principal = await AuthSupport.RequirePrincipalAsync(http, sessions).ConfigureAwait(false);
            if (!http.WebSockets.IsWebSocketRequest)
                throw new ApiException(426, "sync.stream_upgrade_required", "该端点只接受 WebSocket 升级请求。");

            var connection = new StreamConnection(principal.SessionId, http.RequestAborted);
            if (!stream.TryReserve(principal.User.Id, connection))
                throw new ApiException(429, "sync.stream_too_many_connections", "同一账号最多 4 条实时同步连接。", retryAfterSeconds: 5);

            try
            {
                var state = await sync.StreamStateAsync(principal.User.Id, token).ConfigureAwait(false);
                var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                connection.Attach(socket);
                await stream.RunAsync(
                    connection,
                    new StreamHello(state.Epoch, state.Cursor, HealthEndpoints.Version),
                    http.RequestAborted).ConfigureAwait(false);
            }
            catch
            {
                if (connection.Socket is null) connection.Dispose();
                throw;
            }
            finally
            {
                stream.Release(principal.User.Id, connection);
            }
        });

        app.MapPost("/v1/sync/changes", async (JsonElement body, HttpContext http, SessionService sessions, V2CommandExecutor executor, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var command = V2Validation.Parse(body);
            var result = await executor.ExecuteAsync(user.Id, command.DeviceId!, command, token).ConfigureAwait(false);
            var receipt = Receipt(result);
            return Results.Ok(new
            {
                protocol = 2,
                outcome = result.Outcome,
                replayed = result.Replayed,
                receipt,
                cursor = result.AckCursor,
                ackCursor = result.AckCursor,
                changes = result.Changes.Select(c => (object)new { c.Cursor, c.ServerRevision, revision = c.ServerRevision, c.Kind, c.Key, c.Deleted, c.Payload, c.DeviceId, c.CreatedAt, c.OriginOperationId, c.Epoch }).ToArray(),
                change = new { cursor = result.AckCursor, serverRevision = result.Change.ServerRevision, revision = result.Change.ServerRevision, kind = result.Change.Kind, key = result.Change.Key, deleted = result.Change.Deleted, payload = result.Change.Payload, attachments = result.Change.Attachments },
                epoch = result.Epoch ?? result.Changes.LastOrDefault()?.Epoch,
            });
        });

        app.MapGet("/v1/sync/commands/{operationId}", async (string operationId, HttpContext http, SessionService sessions, V2CommandExecutor executor, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await executor.ReceiptAsync(user.Id, operationId, token).ConfigureAwait(false);
            return Results.Ok(new { found = true, receipt = Receipt(result) });
        });

        app.MapGet("/v1/sync/pull", async (string deviceId, long cursor, int? limit, string? epoch, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var page = await sync.PullV2Async(user.Id, V2Validation.DeviceId(deviceId), cursor, limit ?? 100, epoch, token).ConfigureAwait(false);
            return Results.Ok(new { protocol = 2, epoch = page.Epoch, snapshotId = page.SnapshotId, changes = page.Changes.Select(c => (object)c).ToArray(), nextCursor = page.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), hasMore = page.HasMore, floor = page.Floor.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        });

        app.MapGet("/v1/sync/items/{kind}/{key}", async (string kind, string key, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            // N21：任务版本历史端点已删除。?version=N 不再支持，统一按“版本查询已移除”返回 404，
            // 避免旧客户端把它当作仍可读取历史的契约。
            if (http.Request.Query.ContainsKey("version"))
                throw new ApiException(404, "sync.item_not_found", "任务版本历史已移除。");
            var item = await sync.CurrentItemAsync(user.Id, kind, key, token).ConfigureAwait(false)
                ?? throw new ApiException(404, "sync.item_not_found", "项目从未存在。");
            var epoch = await sync.EpochAsync(user.Id, token).ConfigureAwait(false);
            return Results.Ok(new { item, epoch });
        });

        app.MapPost("/v1/sync/snapshots", async (SnapshotRequest request, HttpContext http, SessionService sessions, V2SnapshotService snapshots, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await snapshots.CreateAsync(user.Id, request.DeviceId ?? "", token).ConfigureAwait(false);
            return Results.Ok(JsonDocument.Parse(result.Body).RootElement.Clone());
        });

        app.MapGet("/v1/sync/snapshots/latest", async (HttpContext http, SessionService sessions, V2SnapshotService snapshots, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await snapshots.LatestAsync(user.Id, token).ConfigureAwait(false);
            return result is null ? throw new ApiException(404, "sync.snapshot_not_found", "没有 v2 快照。") : Results.Ok(JsonDocument.Parse(result.Body).RootElement.Clone());
        });

        app.MapGet("/v1/sync/snapshots/{snapshotId}", async (string snapshotId, HttpContext http, SessionService sessions, V2SnapshotService snapshots, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await snapshots.GetAsync(user.Id, snapshotId, token).ConfigureAwait(false);
            return Results.Ok(JsonDocument.Parse(result.Body).RootElement.Clone());
        });

        app.MapGet("/v1/sync/migrations/conflicts", async (HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            return Results.Ok(new { items = await sync.MigrationConflictsAsync(user.Id, token).ConfigureAwait(false) });
        });

        // Controlled legacy migration: import an archived legacy desktop snapshot into the
        // authoritative v2 state (per contract docs/sync-recovery-plan.md §3.6). The archive
        // was stored verbatim by the legacy PUT rejection; this endpoint parses it as a
        // BackupSnapshot and runs the per-item review/adopt path (ImportAsync), which keeps
        // CAS checks and records conflicts instead of replacing anything.
        app.MapPost("/v1/sync/migrations/legacy-backups/{archiveId}/import", async (string archiveId, HttpContext http, SessionService sessions, SyncService sync, Backups.BackupService backups, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var snapshot = await backups.LoadLegacyArchiveAsync(user.Id, archiveId, token).ConfigureAwait(false);
            var result = await sync.ImportAsync(user.Id, snapshot, token).ConfigureAwait(false);
            return Results.Ok(new { result.Epoch, result.Imported, result.Conflicts, result.Unchanged, migrationRequired = result.Conflicts > 0 });
        });

        app.MapGet("/v1/sync/changes", async (string? after, long? cursor, int? limit, string? epoch, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var start = after is not null && long.TryParse(after, out var parsed) ? parsed : cursor ?? 0;
            var result = await sync.PullAsync(user.Id, start, limit ?? 100, token).ConfigureAwait(false);
            return Results.Ok(new { protocol = 2, epoch = epoch ?? "ready", changes = result.Changes.Select(c => (object)c).ToArray(), nextCursor = result.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), hasMore = result.HasMore });
        });
    }

    public sealed record SnapshotRequest(string? DeviceId);
    private static object Receipt(V2Receipt r) => new
    {
        operationId = r.OperationId, requestSha256 = r.RequestSha256, outcome = r.Outcome,
        serverRevision = r.ServerRevision, cursor = r.AckCursor, ackCursor = r.AckCursor,
        change = new { cursor = r.Cursor, r.Change.ServerRevision, revision = r.Change.ServerRevision, r.Change.Kind, r.Change.Key, r.Change.Deleted, r.Change.Payload, r.Change.Attachments },
        changes = r.Changes.Select(c => (object)new { c.Cursor, c.ServerRevision, revision = c.ServerRevision, c.Kind, c.Key, c.Deleted, c.Payload, c.DeviceId, c.CreatedAt, c.OriginOperationId, c.Epoch }).ToArray(),
    };
}
