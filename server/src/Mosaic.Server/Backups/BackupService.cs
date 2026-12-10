using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Mosaic.Server.Data;
using Mosaic.Server.Http;
using Mosaic.Server.Storage;

namespace Mosaic.Server.Backups;

/// <summary>
/// v2 snapshot reads. The only v1 write left is an evidence archive: legacy PUT
/// never writes backups, backup_items or sync_items.
/// </summary>
public sealed class BackupService(Database database, ServerOptions options, TimeProvider timeProvider, UserStorageQuota storageQuota)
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
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        var hash = Sha256Hex(Encoding.UTF8.GetBytes(body));
        if ((request.Items?.Count ?? 0) > options.MaxItemsPerBackup)
            throw new ApiException(400, "backup.invalid", "备份项目数超过上限。");
        // server/README.md: MOSAIC_BACKUP_QUOTA_BYTES is a per-user total quota, not per request.
        if (bodyBytes > options.BackupQuotaBytes)
            throw new ApiException(413, "backup.quota_exceeded", "备份超过每用户总配额。");
        var archiveId = Sync.V2State.NewId();
        try
        {
            return await database.WriteAsync(async (connection, tx, ct) =>
            {
                var existing = await connection.ScalarAsync(tx,
                    "SELECT id FROM legacy_backup_archives WHERE user_id=$user AND device_id=$device AND content_sha256=$hash", ct,
                    ("$user", userId), ("$device", id), ("$hash", hash)).ConfigureAwait(false) as string;
                if (existing is not null) return existing;
                // The category cap above still governs backup-only growth; this check adds the
                // cross-category cap so archives cannot consume space reserved for attachments
                // and snapshots. Throws 413 storage.quota_exceeded inside the transaction.
                await storageQuota.EnsureCanAddAsync(connection, tx, userId, bodyBytes, 0, ct).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, """
                    INSERT INTO legacy_backup_archives(id,user_id,device_id,content_sha256,body_json,received_at)
                    VALUES($id,$user,$device,$hash,$body,$now)
                    """, ct, ("$id", archiveId), ("$user", userId), ("$device", id), ("$hash", hash), ("$body", body),
                    ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
                await EnforceArchiveRetentionAsync(connection, tx, userId, archiveId, bodyBytes, options, ct).ConfigureAwait(false);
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
        var row = await database.ReadAsync<LegacyArchiveRead?>(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT device_id,body_json,content_sha256 FROM legacy_backup_archives WHERE id=$id AND user_id=$user",
            r => new LegacyArchiveRead(r.Str("device_id"), r.Str("body_json"), r.Str("content_sha256")), ct, ("$id", archiveId), ("$user", userId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (row is null) throw new ApiException(404, "backup.archive_not_found", "legacy 备份归档不存在。");
        var computed = Sha256Hex(Encoding.UTF8.GetBytes(row.Body));
        if (!HashEquals(row.ContentSha256, computed))
            throw new ApiException(409, "backup.corrupt", "legacy 备份归档校验失败。");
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
            ContentSha256: computed,
            SizeBytes: Encoding.UTF8.GetByteCount(row.Body),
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
        // docs/sync-recovery-plan.md §3.2: /v1/backups/latest is a legacy-only read.
        // Isolated archives and v2 snapshots must never appear here.
        var latest = await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null, """
            SELECT id FROM backups WHERE user_id=$user ORDER BY created_at DESC,id DESC LIMIT 1
            """, r => r.Str("id"), ct, ("$user", userId)).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (latest is null) return null;
        return (await GetAsync(userId, latest, cancellationToken).ConfigureAwait(false))?.Manifest;
    }

    public async Task<BackupSnapshot?> GetAsync(string userId, string snapshotId, CancellationToken cancellationToken)
    {
        return await database.ReadAsync(async (connection, ct) =>
        {
            var manifest = await connection.SingleAsync(null, """
                SELECT id,created_at,base_snapshot_id,content_sha256,size_bytes,item_count,server_revision,sync_cursor
                FROM backups WHERE user_id=$user AND id=$id
                """, r => new BackupManifest(r.Str("id"), TimeFormat.Iso(r.Long("created_at")), r.NullableStr("base_snapshot_id"), r.Str("content_sha256"),
                    r.Long("size_bytes"), r.Long("item_count"), r.Long("server_revision"), r.Long("sync_cursor")), ct, ("$user", userId), ("$id", snapshotId)).ConfigureAwait(false);
            if (manifest is null) return null;
            var items = await connection.QueryAsync(null, "SELECT kind,item_key,revision,payload_json FROM backup_items WHERE backup_id=$id",
                r => new BackupItem(r.Str("kind"), r.Str("item_key"), r.Long("revision"), JsonDocument.Parse(r.Str("payload_json")).RootElement.Clone()), ct, ("$id", snapshotId)).ConfigureAwait(false);
            // Recompute the canonical content digest before any caller can restore the
            // legacy snapshot; a mismatch is a controlled 409, never a 500 or silent read.
            if (!HashEquals(manifest.ContentSha256, ComputeLegacyContentHash(items)))
                throw new ApiException(409, "backup.corrupt", "备份内容校验失败。");
            return new BackupSnapshot(manifest, items);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnforceArchiveRetentionAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction tx,
        string userId,
        string newArchiveId,
        long newArchiveBytes,
        ServerOptions options,
        CancellationToken ct)
    {
        var older = await connection.QueryAsync(tx, """
            SELECT id, length(CAST(body_json AS BLOB)) AS bytes
            FROM legacy_backup_archives
            WHERE user_id=$user AND id<>$new
            ORDER BY received_at DESC,id DESC
            """, r => new ArchiveSize(r.Str("id"), r.Long("bytes")), ct, ("$user", userId), ("$new", newArchiveId)).ConfigureAwait(false);
        var keep = Math.Max(0, options.BackupRetention - 1);
        var retained = older.Take(keep).ToList();
        foreach (var stale in older.Skip(keep))
            await DeleteArchiveAsync(connection, tx, stale.Id, ct).ConfigureAwait(false);
        var total = newArchiveBytes + retained.Sum(a => a.Bytes);
        for (var index = retained.Count - 1; index >= 0 && total > options.BackupQuotaBytes; index--)
        {
            await DeleteArchiveAsync(connection, tx, retained[index].Id, ct).ConfigureAwait(false);
            total -= retained[index].Bytes;
        }
        if (total > options.BackupQuotaBytes)
            throw new ApiException(413, "backup.quota_exceeded", "备份超过每用户总配额。");
    }

    private static Task<int> DeleteArchiveAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction tx, string id, CancellationToken ct) =>
        connection.ExecuteAsync(tx, "DELETE FROM legacy_backup_archives WHERE id=$id", ct, ("$id", id));

    private static string ComputeLegacyContentHash(IReadOnlyList<BackupItem> items)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var item in items.OrderBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("kind", item.Kind);
                writer.WriteString("key", item.Key);
                writer.WriteNumber("revision", item.Revision);
                writer.WritePropertyName("payload");
                writer.WriteRawValue(JsonCanonicalizer.CanonicalString(item.Payload), skipInputValidation: false);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Sha256Hex(buffer.ToArray());
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool HashEquals(string stored, string computed) =>
        stored.Length == computed.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(stored.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(computed));

    private sealed record LegacyArchiveRead(string DeviceId, string Body, string ContentSha256);
    private sealed record ArchiveSize(string Id, long Bytes);

    public Task RecordRestoreAsync(string userId, string snapshotId, CancellationToken cancellationToken) =>
        database.WriteAsync(async (connection, tx, ct) =>
        {
            // settings_audit is the only audit table in the migrated schema; the previous
            // audit_events name does not exist and made every restore return 500.
            await connection.ExecuteAsync(tx, """
                INSERT INTO settings_audit(user_id,action,created_at) VALUES($user,$action,$now)
                """, ct, ("$user", userId), ("$action", "backup.restore:" + snapshotId), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
            return true;
        }, cancellationToken);
}
