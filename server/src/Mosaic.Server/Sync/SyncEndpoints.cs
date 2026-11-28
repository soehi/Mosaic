using System.Text.Json;
using Mosaic.Server.Auth;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

public static class SyncEndpoints
{
    public static void MapSyncEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/v1/sync/capabilities", async (HttpContext http, SessionService sessions, CancellationToken token) =>
        {
            _ = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            return Results.Ok(new
            {
                protocol = 2, minClientProtocol = 2, epoch = "ready", migrationState = "ready",
                features = new[] { "commands", "reconcile", "materializedSnapshots", "attachmentVersions", "legacyRead" },
                legacyWritesAccepted = false, serverVersion = "0.19.5",
            });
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
                epoch = result.Changes[^1].Epoch,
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
            var item = await sync.CurrentItemAsync(user.Id, kind, key, token).ConfigureAwait(false) ?? throw new ApiException(404, "sync.item_not_found", "项目从未存在。");
            return Results.Ok(new { item, epoch = "ready" });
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
