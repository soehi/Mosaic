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
            r => new AttachmentRef(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.NullableStr("added_at_utc") ?? "", r.Long("server_revision"), r.Flag("deleted")), token, ("$user", userId)).ConfigureAwait(false);
        return new(epoch.Epoch, epoch.MigrationState, floor, cursor,
            items.ToDictionary(i => i.Kind + "\0" + i.Key, i => i.State, StringComparer.Ordinal), attachments);
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    public static async Task EnsureEpochAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, CancellationToken token)
    {
        var state = await connection.ScalarAsync(tx, "SELECT migration_state FROM sync_epochs WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false) as string;
        if (state == "v2" || state == "read_only" || state == "conflict_pending") return;
        if (state is not null) throw new ApiException(409, "sync.migration_conflict", "迁移存在待处理冲突。");

        // An existing legacy desktop has to go through the explicit protected migration.
        var legacy = await connection.ScalarInt64Async(tx,
            "SELECT COUNT(*) FROM backups WHERE user_id=$user AND device_id=$device", token, ("$user", userId), ("$device", deviceId)).ConfigureAwait(false);
        var authoritative = await connection.ScalarInt64Async(tx,
            "SELECT COUNT(*) FROM sync_items WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false);
        if (legacy > 0 && authoritative == 0)
            throw new ApiException(409, "sync.migration_required", "请先上传 legacy 完整快照执行受控迁移。");
        if (authoritative > 0 && legacy > 0)
            throw new ApiException(409, "sync.migration_required", "该设备仍是 legacy，请先通过完整快照证明本地状态。");

        await connection.ExecuteAsync(tx,
            "INSERT INTO sync_epochs(user_id,epoch,migration_state,created_at) VALUES($user,$epoch,'v2',0) ON CONFLICT(user_id) DO NOTHING", token,
            ("$user", userId), ("$epoch", NewId())).ConfigureAwait(false);
        await connection.ExecuteAsync(tx,
            "INSERT INTO sync_cursors(user_id,device_id,cursor,updated_at) VALUES($user,$device,0,0) ON CONFLICT(user_id,device_id) DO UPDATE SET cursor=0,updated_at=0", token,
            ("$user", userId), ("$device", deviceId)).ConfigureAwait(false);
    }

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

    public static async Task<CurrentItemDto> CurrentAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string kind, string key, CancellationToken token)
    {
        var current = await connection.SingleAsync(tx,
            "SELECT server_revision,deleted,payload_json FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key",
            r => new StoredItem(r.Long("server_revision"), r.Flag("deleted"), r.NullableStr("payload_json")), token,
            ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false);
        if (current is null) throw new ApiException(404, "sync.item_not_found", "项目从未存在。");
        var taskId = kind == V2Validation.TaskKind ? V2Validation.TaskId(Parse(current.PayloadJson), key, current.Deleted) : key;
        var attachments = current.Deleted ? new List<AttachmentRef>() : await connection.QueryAsync(tx,
            "SELECT id,task_id,sha256,size_bytes,file_name,deleted,server_revision,added_at_utc FROM attachments WHERE user_id=$user AND task_id=$task ORDER BY id",
            r => new AttachmentRef(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.NullableStr("added_at_utc") ?? "", r.Long("server_revision"), r.Flag("deleted")), token,
            ("$user", userId), ("$task", taskId)).ConfigureAwait(false);
        return new(kind, key, current.ServerRevision, current.Deleted, Parse(current.PayloadJson), attachments);
    }

}

public sealed record ReceiptRecord(string OperationId, string DeviceId, string RequestSha256, string ReceiptJson, string Outcome);
public sealed record StoredAttachment(string Id, string? TaskId, string Sha256, long SizeBytes, string FileName, bool Deleted, long Revision);
public sealed record StoredItem(long ServerRevision, bool Deleted, string? PayloadJson);
public sealed record EpochRecord(string Epoch, string MigrationState, long Cursor, long Floor);
