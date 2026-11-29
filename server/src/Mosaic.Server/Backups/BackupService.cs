using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Backups;

/// <summary>
/// v2 snapshot reads. The only v1 write left is an evidence archive: legacy PUT
/// never writes backups, backup_items or sync_items.
/// </summary>
public sealed class BackupService(Database database, ServerOptions options, TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions ArchiveReadOptions = new(JsonSerializerDefaults.Web);

    public async Task<string> ArchiveLegacyAsync(string userId, string deviceId, BackupUploadRequest request, CancellationToken cancellationToken)
    {
        var id = Sync.V2Validation.DeviceId(deviceId);
        // docs/sync-recovery-plan.md §525: an empty items list is quarantined like any other
        // legacy upload — it must establish the baseline via the controlled import, so only a
        // missing items field is rejected. Local empty stores still reach the 409+archiveId.
        if (request.Items is null)
            throw new ApiException(400, "request.invalid", "备份必须包含项目字段。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.Items)
            if (item.Kind is not ("task" or "setting") || string.IsNullOrWhiteSpace(item.Key)
                || !seen.Add(item.Kind + "\0" + item.Key) || item.Payload.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "request.invalid", "备份项目无效。");
        var body = JsonSerializer.Serialize(request);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        if (body.Length > options.BackupQuotaBytes || (request.Items?.Count ?? 0) > options.MaxItemsPerBackup)
            throw new ApiException(413, "backup.too_large", "备份超过允许大小。");
        var archiveId = Sync.V2State.NewId();
        try
        {
            return await database.WriteAsync(async (connection, tx, ct) =>
            {
                var existing = await connection.ScalarAsync(tx,
                    "SELECT id FROM legacy_backup_archives WHERE user_id=$user AND device_id=$device AND content_sha256=$hash", ct,
                    ("$user", userId), ("$device", id), ("$hash", hash)).ConfigureAwait(false) as string;
                if (existing is not null) return existing;
                await connection.ExecuteAsync(tx, """
                    INSERT INTO legacy_backup_archives(id,user_id,device_id,content_sha256,body_json,received_at)
                    VALUES($id,$user,$device,$hash,$body,$now)
                    """, ct, ("$id", archiveId), ("$user", userId), ("$device", id), ("$hash", hash), ("$body", body),
                    ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
                return archiveId;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
        {
            throw new ApiException(409, "backup.conflict", "备份归档写入冲突，请重试。");
        }
    }

    /// <summary>Reads isolated evidence using both existing PascalCase and web JSON naming.</summary>
    public async Task<BackupSnapshot> LoadLegacyArchiveAsync(string userId, string archiveId, CancellationToken cancellationToken)
    {
        var row = await database.ReadAsync<LegacyArchiveRow?>(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT device_id,body_json FROM legacy_backup_archives WHERE id=$id AND user_id=$user",
            r => new LegacyArchiveRow(r.Str("device_id"), r.Str("body_json")), ct, ("$id", archiveId), ("$user", userId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (row is null) throw new ApiException(404, "backup.archive_not_found", "legacy 备份归档不存在。");
        BackupUploadRequest request;
        try
        {
            request = JsonSerializer.Deserialize<BackupUploadRequest>(row.Body, ArchiveReadOptions) ?? throw new JsonException();
            ValidateLegacyArchive(request);
        }
        catch (Exception error) when (error is JsonException or ApiException)
        {
            throw new ApiException(409, "backup.archive_invalid", "legacy 归档内容无效，未执行迁移。");
        }
        var items = request.Items!.Select(item => new BackupItem(item.Kind!, item.Key!, item.Revision, item.Payload)).ToArray();
        var manifest = new BackupManifest(
            SnapshotId: archiveId,
            CreatedAt: DateTimeOffset.FromUnixTimeSeconds(timeProvider.GetUtcNow().ToUnixTimeSeconds()).ToString("O"),
            BaseSnapshotId: row.DeviceId,
            ContentSha256: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Body))).ToLowerInvariant(),
            SizeBytes: row.Body.Length,
            ItemCount: items.Length,
            ServerRevision: 0,
            Cursor: 0);
        return new BackupSnapshot(manifest, items);
    }

    private static void ValidateLegacyArchive(BackupUploadRequest request)
    {
        if (request.Items is null)
            throw new ApiException(400, "request.invalid", "备份必须包含项目字段。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.Items)
            if (item is null || item.Kind is not ("task" or "setting") || string.IsNullOrWhiteSpace(item.Key)
                || !seen.Add(item.Kind + "\0" + item.Key) || item.Payload.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "request.invalid", "备份项目无效。");
    }

    public async Task<BackupManifest?> GetLatestAsync(string userId, CancellationToken cancellationToken)
    {
        var latest = await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT id FROM sync_snapshots WHERE user_id=$user ORDER BY sequence DESC LIMIT 1", r => r.Str("id"), ct, ("$user", userId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (latest is not null) return (await GetAsync(userId, latest, cancellationToken).ConfigureAwait(false))!.Manifest;
        return await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null, """
            SELECT id,created_at,base_snapshot_id,content_sha256,size_bytes,item_count,server_revision,sync_cursor
            FROM backups WHERE user_id=$user ORDER BY created_at DESC,id DESC LIMIT 1
            """, r => new BackupManifest(r.Str("id"), TimeFormat.Iso(r.Long("created_at")), r.NullableStr("base_snapshot_id"), r.Str("content_sha256"),
                r.Long("size_bytes"), r.Long("item_count"), r.Long("server_revision"), r.Long("sync_cursor")), ct, ("$user", userId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async Task<BackupSnapshot?> GetAsync(string userId, string snapshotId, CancellationToken cancellationToken)
    {
        var v2 = await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT id,sequence,cursor,content_sha256,created_at,body_json FROM sync_snapshots WHERE user_id=$user AND id=$id",
            r => new { Id = r.Str("id"), Sequence = r.Long("sequence"), Cursor = r.Long("cursor"), Hash = r.Str("content_sha256"), CreatedAt = r.Long("created_at"), Body = r.Str("body_json") },
            ct, ("$user", userId), ("$id", snapshotId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (v2 is not null)
        {
            using var doc = JsonDocument.Parse(v2.Body);
            var content = doc.RootElement.TryGetProperty("content", out var nested) ? nested : doc.RootElement;
            var items = content.GetProperty("items").EnumerateArray().Select(item => new BackupItem(
                item.GetProperty("kind").GetString()!, item.GetProperty("key").GetString()!, item.GetProperty("serverRevision").GetInt64(),
                item.TryGetProperty("payload", out var payload) ? payload.Clone() : default)).ToArray();
            var size = Encoding.UTF8.GetByteCount(v2.Body);
            var manifest = new BackupManifest(v2.Id, TimeFormat.Iso(v2.CreatedAt), null, v2.Hash, size, items.Length, v2.Sequence, v2.Cursor);
            return new(manifest, items);
        }
        return await database.ReadAsync(async (connection, ct) =>
        {
            var manifest = await connection.SingleAsync(null, """
                SELECT id,created_at,base_snapshot_id,content_sha256,size_bytes,item_count,server_revision,sync_cursor
                FROM backups WHERE user_id=$user AND id=$id
                """, r => new BackupManifest(r.Str("id"), TimeFormat.Iso(r.Long("created_at")), r.NullableStr("base_snapshot_id"), r.Str("content_sha256"),
                    r.Long("size_bytes"), r.Long("item_count"), r.Long("server_revision"), r.Long("sync_cursor")), ct, ("$user", userId), ("$id", snapshotId)).ConfigureAwait(false);
            if (manifest is null) return null;
            var items = await connection.QueryAsync(null, "SELECT kind,item_key,revision,payload_json FROM backup_items WHERE backup_id=$id ORDER BY kind,item_key",
                r => new BackupItem(r.Str("kind"), r.Str("item_key"), r.Long("revision"), JsonDocument.Parse(r.Str("payload_json")).RootElement.Clone()), ct, ("$id", snapshotId)).ConfigureAwait(false);
            return new BackupSnapshot(manifest, items);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task RecordRestoreAsync(string userId, string snapshotId, CancellationToken cancellationToken) =>
        database.WriteAsync(async (connection, tx, ct) =>
        {
            await connection.ExecuteAsync(tx, """
                INSERT INTO audit_events(user_id,action,created_at) VALUES($user,$action,$now)
                """, ct, ("$user", userId), ("$action", "backup.restore:" + snapshotId), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
            return true;
        }, cancellationToken);
}
