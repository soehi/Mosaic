using System.Text.Json;
using Mosaic.Server.Backups;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>
/// Cursor/floor reads and protected legacy import. There is no server-side
/// incremental v1 write: v2 commands own every authoritative mutation.
/// </summary>
public sealed class SyncService(Database database, TimeProvider timeProvider)
{
    public const int MaxPageSize = 200;
    public async Task<SyncPullResult> PullV2Async(string userId, string deviceId, long cursor, int limit, string? epoch, CancellationToken token)
    {
        if (cursor < 0) throw new ApiException(400, "sync.invalid_cursor", "同步游标无效。");
        limit = Math.Clamp(limit, 1, MaxPageSize);
        return await database.EnsureTransactionAsync(async (connection, tx, ct) =>
        {
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            if ((epoch is not null && epoch != state.Epoch) || cursor < state.Floor || cursor > state.Cursor)
                throw new ApiException(409, "sync.cursor_reset", "同步游标已失效，请获取自包含 v2 快照。");
            var rows = await connection.QueryAsync(tx, """
                SELECT server_revision AS seq,server_revision,kind,item_key,deleted,payload_json,device_id,origin_operation_id,epoch,created_at
                FROM sync_changes WHERE user_id=$user AND server_revision>$cursor ORDER BY server_revision LIMIT $limit
                """, r => new PageChange(r.Long("seq").ToString(System.Globalization.CultureInfo.InvariantCulture), r.Long("server_revision"), r.Str("kind"), r.Str("item_key"), r.Flag("deleted"),
                    V2State.Parse(r.NullableStr("payload_json")), r.NullableStr("device_id") ?? "", TimeFormat.Iso(r.Long("created_at")), r.NullableStr("origin_operation_id"), r.NullableStr("epoch") ?? "ready"), ct, ("$user", userId), ("$cursor", cursor), ("$limit", limit)).ConfigureAwait(false);
            var next = rows.Count == 0 ? cursor : long.Parse(rows[^1].Cursor, System.Globalization.CultureInfo.InvariantCulture);
            foreach (var row in rows)
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
                    VALUES($user,$device,$kind,$key,$revision,$deleted,$payload)
                    ON CONFLICT(user_id,device_id,kind,item_key) DO NOTHING
                    """, ct, ("$snapshot", state.Epoch + ":" + deviceId), ("$user", userId), ("$device", deviceId),
                    ("$kind", row.Kind), ("$key", row.Key), ("$revision", row.ServerRevision), ("$deleted", row.Deleted ? 1 : 0), ("$payload", row.Payload?.GetRawText())).ConfigureAwait(false);
            return new SyncPullResult(rows, next, rows.Count == limit, state.Floor, state.Epoch, state.Epoch);
        }, token).ConfigureAwait(false);
    }

    public async Task<SyncPullResult> PullAsync(string userId, long cursor, int limit, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) =>
        {
            var floor = 0L;
            var rows = await connection.QueryAsync(null, """
                SELECT seq,server_revision,kind,item_key,deleted,payload_json,device_id,origin_operation_id,created_at,epoch
                FROM sync_changes WHERE user_id=$user AND server_revision>$cursor ORDER BY server_revision LIMIT $limit
                """, r => new PageChange(r.Long("seq").ToString(System.Globalization.CultureInfo.InvariantCulture), r.Long("server_revision"), r.Str("kind"), r.Str("item_key"), r.Flag("deleted"),
                    V2State.Parse(r.NullableStr("payload_json")), r.NullableStr("device_id") ?? "", TimeFormat.Iso(r.Long("created_at")), r.NullableStr("origin_operation_id"), r.NullableStr("epoch") ?? "ready"), ct, ("$user", userId), ("$cursor", cursor), ("$limit", Math.Clamp(limit, 1, MaxPageSize))).ConfigureAwait(false);
            return new SyncPullResult(rows, rows.Count == 0 ? cursor : long.Parse(rows[^1].Cursor, System.Globalization.CultureInfo.InvariantCulture), rows.Count == limit, floor, "legacy");
        }, token).ConfigureAwait(false);

    public async Task<CurrentItemDto?> CurrentItemAsync(string userId, string kind, string key, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) =>
        {
            var row = await connection.ScalarAsync(null, "SELECT server_revision FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key", ct, ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false);
            return row is null ? null : await V2State.CurrentAsync(connection, null!, userId, kind, key, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);

    public async Task<IReadOnlyList<SyncConflict>> MigrationConflictsAsync(string userId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) => await connection.QueryAsync(null, """
            SELECT kind,item_key,base_server_revision,local_payload_json,local_client_revision,source,provenance_json,
                (SELECT payload_json FROM sync_items WHERE user_id=$user AND kind=c.kind AND item_key=c.item_key) AS current_payload,
                (SELECT server_revision FROM sync_items WHERE user_id=$user AND kind=c.kind AND item_key=c.item_key) AS current_revision
            FROM sync_migration_conflicts c WHERE user_id=$user AND status='pending' ORDER BY created_at,kind,item_key
            """, r => new SyncConflict(r.Str("kind"), r.Str("item_key"), r.Long("base_server_revision"),
                new CurrentItemDto(r.Str("kind"), r.Str("item_key"), r.Long("current_revision"), r.NullableStr("current_payload") is null, V2State.Parse(r.NullableStr("current_payload")), []),
                r.Str("source"), r.NullableStr("provenance_json")), ct, ("$user", userId)).ConfigureAwait(false), token).ConfigureAwait(false);

    public async Task<MigrationResult> ImportAsync(string userId, string deviceId, string source, BackupSnapshot snapshot, IReadOnlyList<long> knownRevisions, CancellationToken token)
    {
        var digest = Sync.V2Validation.Sha256(JsonSerializer.Serialize(snapshot));
        return await database.WriteAsync(async (connection, tx, ct) =>
        {
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var existing = await connection.ScalarAsync(tx, "SELECT epoch FROM sync_epochs WHERE user_id=$user", ct, ("$user", userId)).ConfigureAwait(false) as string;
            if (existing is null)
            {
                await connection.ExecuteAsync(tx, "INSERT INTO sync_epochs(user_id,epoch,migration_state,created_at) VALUES($user,$epoch,'v2',$now)", ct,
                    ("$user", userId), ("$epoch", V2State.NewId()), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, "INSERT INTO sync_cursors(user_id,cursor,floor,updated_at) VALUES($user,0,0,$now) ON CONFLICT(user_id) DO NOTHING", ct,
                    ("$user", userId), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
            }
            var imported = 0; var conflicts = 0; var unchanged = 0;
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            foreach (var item in snapshot.Items)
            {
                if (item.Kind is not (V2Validation.TaskKind or V2Validation.SettingKind) || item.Key.Length == 0) continue;
                if (item.Kind == V2Validation.SettingKind && !PortableSettings.IsAllowed(item.Key)) continue;
                state.Items.TryGetValue(item.Kind + "\0" + item.Key, out var current);
                var known = knownRevisions.Contains(item.Revision);
                if (current is null)
                {
                    if (item.Payload.ValueKind != JsonValueKind.Null) { await MigrateItemAsync(connection, tx, userId, deviceId, item, digest, ct).ConfigureAwait(false); imported++; }
                    else unchanged++;
                }
                else if (known)
                {
                    // The client has not diverged from the observed server revision.
                    unchanged++;
                }
                else if (await SamePayloadAsync(connection, tx, userId, item, ct).ConfigureAwait(false)) unchanged++;
                else
                {
                    conflicts++;
                    await connection.ExecuteAsync(tx, """
                        INSERT INTO sync_migration_conflicts(id,user_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,local_client_revision,source,provenance_json,status,created_at)
                        VALUES($id,$user,$kind,$key,$base,$authoritative,$local,$revision,$source,$provenance,'pending',$now)
                        ON CONFLICT DO NOTHING
                        """, ct, ("$id", V2State.NewId()), ("$user", userId), ("$kind", item.Kind), ("$key", item.Key), ("$base", current.ServerRevision),
                        ("$authoritative", await PayloadAsync(connection, tx, userId, item, ct).ConfigureAwait(false)), ("$local", item.Payload.GetRawText()), ("$revision", item.Revision),
                        ("$source", source), ("$provenance", digest), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
                }
            }
            if (conflicts > 0)
                await connection.ExecuteAsync(tx, "UPDATE sync_epochs SET migration_state='conflict_pending' WHERE user_id=$user", ct, ("$user", userId)).ConfigureAwait(false);
            return new MigrationResult(state.Epoch, imported, conflicts, unchanged);
        }, token).ConfigureAwait(false);
    }

    private static async Task MigrateItemAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction tx, string userId, string deviceId, BackupItem item, string digest, CancellationToken token)
    {
        var cursor = await connection.ScalarInt64Async(tx, "SELECT COALESCE(MAX(seq),0)+1 FROM sync_changes WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false);
        var epoch = await connection.ScalarAsync(tx, "SELECT epoch FROM sync_epochs WHERE user_id=$user", token, ("$user", userId)).ConfigureAwait(false) as string;
        var now = 0L;
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_items(user_id,kind,item_key,server_revision,payload_json,deleted,client_revision,device_id,updated_at,origin_operation_id,schema_version)
            VALUES($user,$kind,$key,$revision,$payload,0,$client,$device,$now,$origin,2)
            """, token, ("$user", userId), ("$kind", item.Kind), ("$key", item.Key), ("$revision", cursor), ("$payload", item.Payload.GetRawText()), ("$client", item.Revision), ("$device", deviceId), ("$now", now), ("$origin", digest)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_changes(user_id,seq,server_revision,kind,item_key,deleted,payload_json,device_id,created_at,epoch,origin_operation_id,schema_version)
            VALUES($user,$revision,$revision,$kind,$key,0,$payload,$device,$now,$epoch,$origin,2)
            """, token, ("$user", userId), ("$revision", cursor), ("$kind", item.Kind), ("$key", item.Key), ("$payload", item.Payload.GetRawText()), ("$device", deviceId), ("$now", now), ("$epoch", epoch), ("$origin", digest)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, "INSERT INTO sync_cursors(user_id,device_id,cursor,updated_at) VALUES($user,$device,$cursor,$now) ON CONFLICT(user_id,device_id) DO UPDATE SET cursor=excluded.cursor,updated_at=excluded.updated_at", token,
            ("$user", userId), ("$device", deviceId), ("$cursor", cursor), ("$now", now)).ConfigureAwait(false);
    }

    private static async Task<string?> PayloadAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction tx, string userId, BackupItem item, CancellationToken token) =>
        await connection.ScalarAsync(tx, "SELECT payload_json FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key", token, ("$user", userId), ("$kind", item.Kind), ("$key", item.Key)).ConfigureAwait(false) as string;
    private static async Task<bool> SamePayloadAsync(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction tx, string userId, BackupItem item, CancellationToken token) =>
        await PayloadAsync(connection, tx, userId, item, token) == item.Payload.GetRawText();
}

public sealed record SyncChangeRequest(string? DeviceId, string? Kind, string? Key, JsonElement Payload, bool? Deleted, long? BaseServerRevision, long? ClientRevision, string? IdempotencyKey);
public sealed record SyncChange(long Seq, long ServerRevision, string Kind, string Key, bool Deleted, JsonElement? Payload, string DeviceId, long CreatedAt);
public sealed record SyncPullResult(IReadOnlyList<PageChange> Changes, long Cursor, bool HasMore, long Floor, string? Epoch = null, string? SnapshotId = null);
public sealed record MigrationResult(string Epoch, int Imported, int Conflicts, int Unchanged);
