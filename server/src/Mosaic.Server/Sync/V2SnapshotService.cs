using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Backups;
using Mosaic.Server.Data;
using Mosaic.Server.Http;
using Mosaic.Server.Storage;

namespace Mosaic.Server.Sync;

/// <summary>
/// A v2 snapshot is one serializable materialization. Content, cursor, item rows
/// and device read-proofs commit together; pruning the snapshot removes its proofs.
/// </summary>
public sealed class V2SnapshotService(Database database, ServerOptions options, TimeProvider clock, UserStorageQuota storageQuota)
{
    public async Task<SnapshotResult> CreateAsync(string userId, string deviceId, CancellationToken token)
    {
        V2Validation.DeviceId(deviceId);
        return await database.WriteAsync<SnapshotResult>(async (connection, tx, ct) =>
        {
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            var rows = await connection.QueryAsync(tx, """
                SELECT kind,item_key,server_revision,deleted,payload_json,origin_operation_id
                FROM sync_items WHERE user_id=$user ORDER BY kind,item_key
                """, r => new SnapshotRow(r.Str("kind"), r.Str("item_key"), r.Long("server_revision"), r.Flag("deleted"), r.NullableStr("payload_json"), r.NullableStr("origin_operation_id")), ct, ("$user", userId)).ConfigureAwait(false);
            var attachments = await connection.QueryAsync(tx, """
                SELECT id,task_id,sha256,size_bytes,file_name,deleted,server_revision,added_at_utc
                FROM attachments WHERE user_id=$user ORDER BY id
                """, r => new AttachmentRef(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.NullableStr("added_at_utc") ?? "1970-01-01T00:00:00.0000000Z", r.Long("server_revision"), r.Flag("deleted")), ct, ("$user", userId)).ConfigureAwait(false);
            var snapshotId = V2State.NewId();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            var sequence = await connection.ScalarInt64Async(tx, "SELECT COALESCE(MAX(sequence),0)+1 FROM sync_snapshots WHERE user_id=$user", ct, ("$user", userId)).ConfigureAwait(false);
            var attachmentLookup = attachments.Where(a => a.TaskId is not null && !a.Deleted)
                .GroupBy(a => a.TaskId!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<AttachmentRef>)g.ToList(), StringComparer.OrdinalIgnoreCase);
            var items = rows.Select(r => new Dictionary<string, object?>
            {
                ["kind"] = r.Kind, ["key"] = r.Key, ["serverRevision"] = r.ServerRevision, ["revision"] = r.ServerRevision,
                ["deleted"] = r.Deleted, ["payload"] = V2State.Parse(r.PayloadJson),
                ["attachments"] = r.Kind == V2Validation.TaskKind && attachmentLookup.TryGetValue(V2Validation.TaskId(V2State.Parse(r.PayloadJson), r.Key, r.Deleted), out var refs)
                    ? refs : [],
            }).ToArray();
            var hashInput = new Dictionary<string, object?>
            {
                ["format"] = "mosaic-sync-snapshot-v2", ["epoch"] = state.Epoch,
                ["cursor"] = state.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), ["items"] = items,
            };
            var canonical = JsonCanonicalizer.CanonicalString(JsonDocument.Parse(JsonSerializer.Serialize(hashInput, V2Json.Options)).RootElement);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
            var body = JsonSerializer.Serialize(new
            {
                protocol = 2, format = "mosaic-sync-snapshot-v2", snapshotId, sequence, epoch = state.Epoch,
                floor = state.Floor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cursor = state.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                startCursor = state.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), selfContained = true,
                createdAt = TimeFormat.Iso(now), contentSha256 = hash,
                items, pendingConflictCount = 0,
            }, V2Json.Options);
            // Prune before enforcing the cross-category cap: the new snapshot is not inserted
            // yet, so this leaves room for exactly SyncSnapshotRetention rows after the insert.
            foreach (var old in await connection.QueryAsync(tx, "SELECT id FROM sync_snapshots WHERE user_id=$user ORDER BY sequence DESC LIMIT -1 OFFSET $keep", r => r.Str("id"), ct, ("$user", userId), ("$keep", Math.Max(0, options.SyncSnapshotRetention - 1))).ConfigureAwait(false))
            {
                await connection.ExecuteAsync(tx, "DELETE FROM sync_snapshot_items WHERE snapshot_id=$id", ct, ("$id", old)).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, "DELETE FROM sync_snapshots WHERE id=$id", ct, ("$id", old)).ConfigureAwait(false);
            }
            // 413 storage.quota_exceeded aborts the whole transaction, so no snapshot row,
            // item row or epoch mutation from this attempt survives.
            await storageQuota.EnsureCanAddAsync(connection, tx, userId, Encoding.UTF8.GetByteCount(body), 0, ct).ConfigureAwait(false);
            await connection.ExecuteAsync(tx, """
                INSERT INTO sync_snapshots(id,user_id,sequence,epoch,floor,cursor,content_sha256,body_json,created_at)
                VALUES($id,$user,$sequence,$epoch,$floor,$cursor,$hash,$body,$now)
                """, ct, ("$id", snapshotId), ("$user", userId), ("$sequence", sequence), ("$epoch", state.Epoch), ("$floor", state.Floor), ("$cursor", state.Cursor), ("$hash", hash), ("$body", body), ("$now", now)).ConfigureAwait(false);
            foreach (var row in rows)
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_snapshot_items(snapshot_id,user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
                    VALUES($snapshot,$user,$device,$kind,$key,$revision,$deleted,$payload)
                    ON CONFLICT(snapshot_id,kind,item_key) DO NOTHING
                    """, ct, ("$snapshot", snapshotId), ("$user", userId), ("$device", deviceId), ("$kind", row.Kind), ("$key", row.Key),
                    ("$revision", row.ServerRevision), ("$deleted", row.Deleted ? 1 : 0), ("$payload", row.PayloadJson)).ConfigureAwait(false);
            return new(snapshotId, sequence, state.Cursor, body);
        }, token).ConfigureAwait(false);
    }

    public async Task<SnapshotResult?> LatestAsync(string userId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT id,sequence,cursor,content_sha256,created_at,body_json FROM sync_snapshots WHERE user_id=$user ORDER BY sequence DESC LIMIT 1",
            r => new SnapshotResult(r.Str("id"), r.Long("sequence"), r.Long("cursor"), r.Str("body_json")), ct, ("$user", userId)).ConfigureAwait(false), token).ConfigureAwait(false);

    public async Task<SnapshotResult> GetAsync(string userId, string snapshotId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) => await connection.SingleAsync(null,
            "SELECT id,sequence,cursor,content_sha256,created_at,body_json FROM sync_snapshots WHERE user_id=$user AND id=$id",
            r => new SnapshotResult(r.Str("id"), r.Long("sequence"), r.Long("cursor"), r.Str("body_json")), ct,
            ("$user", userId), ("$id", snapshotId)).ConfigureAwait(false), token).ConfigureAwait(false)
        ?? throw new ApiException(404, "sync.snapshot_not_found", "找不到该 v2 快照。");
}

public sealed record SnapshotResult(string Id, long Sequence, long Cursor, string Body);
public sealed record SnapshotIdentity(string Id, string Body);
internal sealed record SnapshotRow(string Kind, string Key, long ServerRevision, bool Deleted, string? PayloadJson, string? OriginOperationId);
