using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Serializable reads of the v2 authoritative state and the protected migration gate.</summary>
public static class V2State
{
    public static async Task<SyncStateSnapshot> LoadAsync(SqliteConnection connection, SqliteTransaction tx, string userId, CancellationToken token)
    {
        var epoch = await connection.SingleAsync(tx,
            "SELECT epoch, migration_state, cursor, floor FROM sync_epochs WHERE user_id=$user",
            r => new EpochRecord(r.Str("epoch"), r.Str("migration_state"), r.Long("cursor"), r.Long("floor")), token, ("$user", userId)).ConfigureAwait(false);
        if (epoch is null) throw new ApiException(503, "sync.migration_pending", "尚未完成受控 v2 迁移。");
        var floor = epoch.Floor;
        var cursor = epoch.Cursor;
        var items = await connection.QueryAsync(tx,
            "SELECT kind,item_key,server_revision,origin_operation_id FROM sync_items WHERE user_id=$user ORDER BY kind,item_key",
            r => (Kind: r.Str("kind"), Key: r.Str("item_key"), State: new CurrentState(r.Long("server_revision"), r.NullableStr("origin_operation_id"))), token, ("$user", userId)).ConfigureAwait(false);
        var attachments = await connection.QueryAsync(tx,
            "SELECT id,task_id,sha256,size_bytes,file_name,deleted,server_revision,added_at_utc FROM attachments WHERE user_id=$user ORDER BY id",
            r => new AttachmentRef(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.NullableStr("added_at_utc") ?? "1970-01-01T00:00:00.0000000Z", r.Long("server_revision"), r.Flag("deleted")), token, ("$user", userId)).ConfigureAwait(false);
        return new(epoch.Epoch, epoch.MigrationState, floor, cursor,
            items.ToDictionary(i => i.Kind + "\0" + i.Key, i => i.State, StringComparer.Ordinal), attachments);
    }

    /// <summary>
    /// Reads the epoch row without creating one or throwing when migration has not
    /// started yet. Capabilities needs this so a legacy account keeps receiving a
    /// 200 with its real (pending) state instead of failing the capability probe.
    /// </summary>
    public static async Task<EpochRecord?> TryLoadAsync(SqliteConnection connection, SqliteTransaction? tx, string userId, CancellationToken token) =>
        await connection.SingleAsync(tx,
            "SELECT epoch, migration_state, cursor, floor FROM sync_epochs WHERE user_id=$user",
            r => new EpochRecord(r.Str("epoch"), r.Str("migration_state"), r.Long("cursor"), r.Long("floor")), token, ("$user", userId)).ConfigureAwait(false);

    public static string NewId() => Guid.NewGuid().ToString("N");

    public static async Task EnsureEpochAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, CancellationToken token)
    {
        var state = await connection.ScalarAsync(tx, "SELECT migration_state FROM sync_epochs WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false) as string;
        if (state == "v2" || state == "read_only" || state == "conflict_pending") return;
        if (state == "legacy") throw new ApiException(409, "sync.migration_required", "请先上传 legacy 完整快照执行受控迁移。");
        if (state is not null) throw new ApiException(409, "sync.migration_conflict", "迁移存在待处理冲突。");

        var legacy = await connection.ScalarInt64Async(tx,
            "SELECT EXISTS(SELECT 1 FROM backups WHERE user_id=$user)", token, ("$user", userId)).ConfigureAwait(false);
        if (legacy != 0)
            throw new ApiException(409, "sync.migration_required", "请先上传 legacy 完整快照执行受控迁移。");

        await EstablishBaselineAsync(connection, tx, userId, deviceId, 0, token).ConfigureAwait(false);
    }

    public static async Task EstablishBaselineAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, long now, CancellationToken token)
    {
        var existing = await connection.ScalarAsync(tx, "SELECT migration_state FROM sync_epochs WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false) as string;
        if (existing is "v2" or "conflict_pending") return;
        if (existing is not null and not "legacy")
            throw new ApiException(409, "sync.migration_conflict", "当前账户状态不允许建立迁移基线。");

        // V1 stored the original key. Preserve the accepted row and its revision while
        // making prefixed task keys addressable through v2's canonical key space.
        var duplicate = await connection.ScalarInt64Async(tx, """
            SELECT EXISTS(SELECT 1 FROM sync_items WHERE user_id=$user AND kind='task'
                GROUP BY lower(CASE WHEN lower(substr(item_key,1,5))='task.' THEN substr(item_key,6) ELSE item_key END) HAVING count(*)>1)
            """, token, ("$user", userId)).ConfigureAwait(false);
        if (duplicate != 0)
            throw new ApiException(409, "sync.migration_conflict", "历史任务键重复，需要先核对服务端历史记录。");
        await connection.ExecuteAsync(tx, """
            UPDATE sync_items SET item_key=lower(CASE WHEN lower(substr(item_key,1,5))='task.' THEN substr(item_key,6) ELSE item_key END)
            WHERE user_id=$user AND kind='task'
            """, token, ("$user", userId)).ConfigureAwait(false);
        // The change log carries the same legacy keys as the items it produced; leaving them
        // prefixed would stream old keys out of /v1/sync/pull after the migration epoch.
        // Keep seq/server_revision untouched so client cursors stay valid.
        await connection.ExecuteAsync(tx, """
            UPDATE sync_changes SET item_key=lower(CASE WHEN lower(substr(item_key,1,5))='task.' THEN substr(item_key,6) ELSE item_key END)
            WHERE user_id=$user AND kind='task'
            """, token, ("$user", userId)).ConfigureAwait(false);
        var cursor = await connection.ScalarInt64Async(tx, """
            SELECT max(COALESCE((SELECT max(server_revision) FROM sync_items WHERE user_id=$user),0),
                       COALESCE((SELECT max(server_revision) FROM sync_changes WHERE user_id=$user),0),
                       COALESCE((SELECT revision FROM sync_counters WHERE user_id=$user),0),
                       COALESCE((SELECT cursor FROM sync_epochs WHERE user_id=$user),0))
            """, token, ("$user", userId)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_epochs(user_id,epoch,migration_state,cursor,floor,created_at) VALUES($user,$epoch,'v2',$cursor,$cursor,$now)
            ON CONFLICT(user_id) DO UPDATE SET epoch=excluded.epoch,migration_state='v2',cursor=excluded.cursor,floor=excluded.floor,created_at=excluded.created_at
            """, token, ("$user", userId), ("$epoch", NewId()), ("$cursor", cursor), ("$now", now)).ConfigureAwait(false);
        await RecordProgressAsync(connection, tx, userId, deviceId, cursor, now, token).ConfigureAwait(false);
    }

    internal static async Task RecordProgressAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, long cursor, long now, CancellationToken token)
    {
        await connection.ExecuteAsync(tx, "UPDATE sync_epochs SET cursor=$cursor WHERE user_id=$user", token, ("$user", userId), ("$cursor", cursor)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_counters(user_id,revision) VALUES($user,$cursor)
            ON CONFLICT(user_id) DO UPDATE SET revision=max(sync_counters.revision,excluded.revision)
            """, token, ("$user", userId), ("$cursor", cursor)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_cursors(user_id,device_id,cursor,updated_at) VALUES($user,$device,$cursor,$now)
            ON CONFLICT(user_id,device_id) DO UPDATE SET cursor=max(sync_cursors.cursor,excluded.cursor),updated_at=excluded.updated_at
            """, token, ("$user", userId), ("$device", deviceId), ("$cursor", cursor), ("$now", now)).ConfigureAwait(false);
    }

    public static async Task<bool> HasPendingMigrationAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string kind, string key, CancellationToken token)
    {
        var existing = await connection.ScalarInt64Async(tx,
            "SELECT EXISTS(SELECT 1 FROM sync_migration_conflicts WHERE user_id=$user AND kind=$kind AND item_key=$key AND status='pending')",
            token, ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false);
        return existing != 0;
    }

    public static async Task<long> PendingMigrationsAsync(SqliteConnection connection, SqliteTransaction tx, string userId, CancellationToken token) =>
        await connection.ScalarInt64Async(tx,
            "SELECT COUNT(*) FROM sync_migration_conflicts WHERE user_id=$user AND status='pending'",
            token, ("$user", userId)).ConfigureAwait(false);

    public static async Task<ReceiptRecord?> FindReceiptAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string operationId, string deviceId, CancellationToken token)
    {
        var record = await connection.SingleAsync(tx,
            "SELECT operation_id,device_id,request_sha256,receipt_json,outcome FROM sync_commands WHERE user_id=$user AND operation_id=$operation",
            r => new ReceiptRecord(r.Str("operation_id"), r.Str("device_id"), r.Str("request_sha256"), r.Str("receipt_json"), r.Str("outcome")), token,
            ("$user", userId), ("$operation", operationId)).ConfigureAwait(false);
        if (record is null) return null;
        if (record.DeviceId != deviceId) throw new ApiException(409, "sync.idempotency_conflict", "operationId 已由另一设备使用。");
        return record;
    }

    public static JsonElement Parse(string? json)
    {
        using var document = JsonDocument.Parse(json ?? "null");
        return document.RootElement.Clone();
    }

    public static async Task<CurrentItemDto> CurrentAsync(SqliteConnection connection, SqliteTransaction? tx, string userId, string kind, string key, CancellationToken token)
    {
        var current = await connection.SingleAsync(tx,
            "SELECT server_revision,deleted,payload_json,task_version FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key",
            r => new { Revision = r.Long("server_revision"), Deleted = r.Flag("deleted"), Payload = r.NullableStr("payload_json"), Version = r.IsDBNull(r.GetOrdinal("task_version")) ? (long?)null : r.Long("task_version") }, token,
            ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false);
        if (current is null) throw new ApiException(404, "sync.item_not_found", "项目从未存在。");
        var payload = Parse(current.Payload);
        var taskId = kind == V2Validation.TaskKind ? V2Validation.TaskId(payload, key, current.Deleted) : key;
        var attachments = current.Deleted ? new List<AttachmentRef>() : await connection.QueryAsync(tx,
            "SELECT id,task_id,sha256,size_bytes,file_name,deleted,server_revision,added_at_utc FROM attachments WHERE user_id=$user AND task_id=$task ORDER BY id",
            r => new AttachmentRef(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.NullableStr("added_at_utc") ?? "1970-01-01T00:00:00.0000000Z", r.Long("server_revision"), r.Flag("deleted")), token,
            ("$user", userId), ("$task", taskId)).ConfigureAwait(false);
        return new(kind, key, current.Revision, current.Deleted, payload, attachments, current.Version);
    }

}

public sealed record ReceiptRecord(string OperationId, string DeviceId, string RequestSha256, string ReceiptJson, string Outcome);
public sealed record StoredAttachment(string Id, string? TaskId, string Sha256, long SizeBytes, string FileName, bool Deleted, long Revision);
public sealed record StoredItem(long ServerRevision, bool Deleted, string? PayloadJson);
public sealed record EpochRecord(string Epoch, string MigrationState, long Cursor, long Floor);
