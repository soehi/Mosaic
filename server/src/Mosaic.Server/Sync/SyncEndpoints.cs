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
                syncProtocol = 2, canonicalization = "mosaic-canonical-json-v2",
                features = new[] { "commands", "permanent-receipts", "task-attachment-atomic", "self-contained-snapshots", "cursor-deduplication", "migration-conflicts" },
                minSupportedProtocol = 2,
            });
        });

        // Single-item v1 writes are explicitly rejected rather than silently writing a
        // half-versioned aggregate. Legacy v1 change reads remain below for old clients.
        app.MapPost("/v1/sync/changes", async (HttpContext http, SessionService sessions, CancellationToken token) =>
        {
            _ = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            throw new ApiException(400, "sync.protocol_unsupported", "请通过 POST /v1/sync/commands 提交 syncProtocol=2 命令。");
        });

        app.MapPost("/v1/sync/commands", async (HttpContext http, JsonElement body, SessionService sessions, V2CommandExecutor executor, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            if (!body.TryGetProperty("deviceId", out var deviceElement) || !body.TryGetProperty("protocol", out var protocol) || protocol.GetInt32() != 2)
                throw new ApiException(400, "sync.protocol_unsupported", "只支持 syncProtocol=2。");
            if (!body.TryGetProperty("command", out var commandElement)) throw new ApiException(400, "request.invalid", "缺少 command。");
            V2Validation.NoUnknownFields(commandElement);
            var deviceId = V2Validation.DeviceId(deviceElement.GetString());
            var command = commandElement.Deserialize<V2SyncCommand>(V2Json.Options) ?? throw new ApiException(400, "request.invalid", "command 无效。");
            var result = await executor.ExecuteAsync(user.Id, deviceId, command, token).ConfigureAwait(false);
            return Results.Ok(new { operationId = command.OperationId, outcome = result.Outcome, result = ReceiptDto(result), receipt = ReceiptDto(result) });
        });

        app.MapGet("/v1/sync/receipts/{operationId}", async (string operationId, HttpContext http, SessionService sessions, V2CommandExecutor executor, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await executor.ReceiptAsync(user.Id, operationId, token).ConfigureAwait(false);
            return Results.Ok(new { operationId, outcome = result.Outcome, result = ReceiptDto(result), receipt = ReceiptDto(result) });
        });

        app.MapGet("/v1/sync/pull", async (string deviceId, long cursor, int? limit, string? epoch, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var page = await sync.PullV2Async(user.Id, V2Validation.DeviceId(deviceId), cursor, limit ?? 100, epoch, token).ConfigureAwait(false);
            return Results.Ok(new { items = page.Changes.Select(ChangeDto).ToArray(), nextCursor = page.Cursor, hasMore = page.HasMore, cursorFrom = cursor, floor = page.Floor, epoch = page.Epoch });
        });

        app.MapGet("/v1/sync/items/{kind}/{key}", async (string kind, string key, string deviceId, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await sync.CurrentItemAsync(user.Id, kind, key, token).ConfigureAwait(false);
            return Results.Ok(new { item = result is null ? null : CurrentDto(result) });
        });

        app.MapPost("/v1/sync/snapshots", async (SnapshotRequest request, HttpContext http, SessionService sessions, V2SnapshotService snapshots, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await snapshots.CreateAsync(user.Id, request.DeviceId ?? "", token).ConfigureAwait(false);
            return Results.Ok(JsonDocument.Parse(result.Body).RootElement.Clone());
        });

        app.MapGet("/v1/sync/migrations/conflicts", async (HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            return Results.Ok(new { items = await sync.MigrationConflictsAsync(user.Id, token).ConfigureAwait(false) });
        });

        app.MapGet("/v1/sync/changes", async (long cursor, int? limit, HttpContext http, SessionService sessions, SyncService sync, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var result = await sync.PullAsync(user.Id, cursor, limit ?? 100, token).ConfigureAwait(false);
            return Results.Ok(new { items = result.Changes.Select(ChangeDto).ToArray(), nextCursor = result.Cursor, hasMore = result.HasMore, cursorFrom = cursor, floor = result.Floor, epoch = result.Epoch });
        });
    }

    public sealed record SnapshotRequest(string? DeviceId);
    private static object ReceiptDto(V2Receipt receipt) => new
    {
        outcome = receipt.Outcome, serverRevision = receipt.ServerRevision, authoritative = receipt.Authoritative is null ? null : CurrentDto(receipt.Authoritative),
        conflicts = receipt.Conflicts ?? [], cursor = receipt.Cursor, migrationState = receipt.MigrationState,
    };
    private static object CurrentDto(CurrentItemDto item) => new { kind = item.Kind, key = item.Key, serverRevision = item.ServerRevision, deleted = item.Deleted, payload = item.Payload, attachments = item.Attachments };
    private static object ChangeDto(PageChange change) => new
    {
        seq = change.Seq, serverRevision = change.ServerRevision, kind = change.Kind, key = change.Key,
        deleted = change.Deleted, payload = change.Payload, epoch = change.Epoch, createdAt = TimeFormat.Iso(change.CreatedAt),
    };
    private static object ChangeDto(SyncChange change) => new
    {
        seq = change.Seq, serverRevision = change.ServerRevision, kind = change.Kind, key = change.Key,
        deleted = change.Deleted, payload = change.Payload, deviceId = change.DeviceId, createdAt = TimeFormat.Iso(change.CreatedAt),
    };
}
