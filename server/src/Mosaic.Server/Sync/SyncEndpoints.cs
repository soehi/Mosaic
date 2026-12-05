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
                // N14：taskVersions 能力已撤下；GET ?version=N 端点与既有历史行保持可读。
                features = new[] { "commands", "reconcile", "materializedSnapshots", "attachmentVersions", "legacyRead", "stream" },
                legacyWritesAccepted = false, serverVersion = HealthEndpoints.Version,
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
                changes = result.Changes.Select(c => (object)new { c.Cursor, c.ServerRevision, revision = c.ServerRevision, c.Kind, c.Key, c.Deleted, c.Payload, c.DeviceId, c.CreatedAt, c.OriginOperationId, c.Epoch, c.TaskVersion }).ToArray(),
                change = new { cursor = result.AckCursor, serverRevision = result.Change.ServerRevision, revision = result.Change.ServerRevision, kind = result.Change.Kind, key = result.Change.Key, deleted = result.Change.Deleted, payload = result.Change.Payload, attachments = result.Change.Attachments, taskVersion = result.Change.TaskVersion },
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
            // 框架默认的 long? 绑定会把 ?version=abc 变成通用 400 且没有业务错误码，
            // 这里显式解析，保证非法值与非 task kind 都返回 sync.invalid_task_version。
            long? version = null;
            if (http.Request.Query.TryGetValue("version", out var raw))
            {
                if (raw.Count != 1
                    || !long.TryParse(raw[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                    || kind != V2Validation.TaskKind
                    || parsed < 1)
                    throw new ApiException(400, "sync.invalid_task_version", "任务版本号必须是正整数。");
                version = parsed;
            }
            if (version is { } number)
            {
                var historical = await sync.TaskVersionAsync(user.Id, key, number, token).ConfigureAwait(false)
                    ?? throw new ApiException(404, "sync.task_version_not_found", "没有该版本的历史记录。");
                return Results.Ok(new { item = historical });
            }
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
        change = new { cursor = r.Cursor, r.Change.ServerRevision, revision = r.Change.ServerRevision, r.Change.Kind, r.Change.Key, r.Change.Deleted, r.Change.Payload, r.Change.Attachments, r.Change.TaskVersion },
        changes = r.Changes.Select(c => (object)new { c.Cursor, c.ServerRevision, revision = c.ServerRevision, c.Kind, c.Key, c.Deleted, c.Payload, c.DeviceId, c.CreatedAt, c.OriginOperationId, c.Epoch, c.TaskVersion }).ToArray(),
    };
}
