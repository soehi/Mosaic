using System.Globalization;
using Mosaic.Server.Auth;
using Mosaic.Server.Http;
using Mosaic.Server.Sync;

namespace Mosaic.Server.Backups;

public static class BackupEndpoints
{
    public static void MapBackupEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPut("/v1/backups", async (BackupUploadRequest body, HttpContext http, SessionService sessions, BackupService backups, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var deviceId = V2Validation.DeviceId(body.DeviceId);
            var archiveId = await backups.ArchiveLegacyAsync(user.Id, deviceId, body, token).ConfigureAwait(false);
            throw new ApiException(409, "backup.legacy_write_unsupported", "旧整包备份已隔离归档，必须迁移到 syncProtocol=2。", new { requiresProtocol = 2, archiveId, archived = true, migrationRequired = true });
        });
        app.MapGet("/v1/backups/latest", async (HttpContext http, SessionService sessions, BackupService backups, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var manifest = await backups.GetLatestAsync(user.Id, token).ConfigureAwait(false) ?? throw NotFound();
            return Results.Ok(ManifestDto(manifest));
        });
        app.MapGet("/v1/backups/{snapshotId}", async (string snapshotId, HttpContext http, SessionService sessions, BackupService backups, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            var snapshot = await backups.GetAsync(user.Id, snapshotId, token).ConfigureAwait(false) ?? throw NotFound();
            return Results.Ok(SnapshotDto(snapshot));
        });
        app.MapPost("/v1/backups/{snapshotId}/restore", async (string snapshotId, HttpContext http, SessionService sessions, BackupService backups, SyncService sync, SyncStreamHub stream, CancellationToken token) =>
        {
            var user = await AuthSupport.RequireUserAsync(http, sessions).ConfigureAwait(false);
            _ = await backups.GetAsync(user.Id, snapshotId, token).ConfigureAwait(false) ?? throw NotFound();
            await backups.RecordRestoreAsync(user.Id, snapshotId, token).ConfigureAwait(false);

            // Restore is a whole-account change: empty keys tell every connected client
            // to pull the full range at the post-restore cursor.
            if (stream.HasConnections(user.Id))
            {
                var state = await sync.StreamStateAsync(user.Id, token).ConfigureAwait(false);
                stream.BroadcastChange(user.Id, state.Epoch, state.Cursor, [], string.Empty);
            }

            return Results.Ok(new { restored = true, snapshotId });
        });
    }

    private static object ManifestDto(BackupManifest manifest) => new
    {
        snapshotId = manifest.SnapshotId,
        createdAt = manifest.CreatedAt,
        baseSnapshotId = manifest.BaseSnapshotId,
        contentSha256 = manifest.ContentSha256,
        sizeBytes = manifest.SizeBytes,
        itemCount = manifest.ItemCount,
        serverRevision = manifest.ServerRevision,
        cursor = manifest.Cursor,
    };
    private static object SnapshotDto(BackupSnapshot snapshot) => new
    {
        manifest = ManifestDto(snapshot.Manifest),
        items = snapshot.Items.Select(item => new { kind = item.Kind, key = item.Key, revision = item.Revision, serverRevision = item.Revision, deleted = item.Payload.ValueKind == System.Text.Json.JsonValueKind.Null, payload = item.Payload }).ToArray(),
    };
    private static ApiException NotFound() => new(404, "backup.not_found", "找不到该备份。");
}
