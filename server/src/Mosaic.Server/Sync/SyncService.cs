using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Backups;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Cursor/floor reads and protected legacy import.</summary>
public sealed class SyncService(Database database, TimeProvider timeProvider, ILogger<SyncService> logger, SyncStreamHub stream)
{
    public const int MaxPageSize = 200;

    /// <summary>
    /// Returns the account's real v2 epoch and migration state. A fresh account with
    /// no legacy backups gets its baseline here (the same row POST /v1/sync/snapshots
    /// would create), so the capability probe never reports a placeholder epoch. A
    /// legacy account stays readable and reports <c>legacy</c> instead of failing the
    /// probe, which keeps the desktop migration path reachable.
    /// </summary>
    public async Task<SyncCapabilityState> CapabilitiesAsync(string userId, CancellationToken token) =>
        await database.WriteAsync(async (connection, tx, ct) =>
        {
            var state = await V2State.TryLoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            if (state is not null)
            {
                return new SyncCapabilityState(state.Epoch, state.MigrationState);
            }

            var legacy = await connection.ScalarInt64Async(tx,
                "SELECT EXISTS(SELECT 1 FROM backups WHERE user_id=$user)", ct, ("$user", userId)).ConfigureAwait(false);
            if (legacy != 0)
            {
                return new SyncCapabilityState("", "legacy");
            }

            await V2State.EstablishBaselineAsync(connection, tx, userId, "server", timeProvider.GetUtcNow().ToUnixTimeSeconds(), ct).ConfigureAwait(false);
            state = await V2State.TryLoadAsync(connection, tx, userId, ct).ConfigureAwait(false)
                ?? throw new ApiException(503, "sync.migration_pending", "尚未完成受控 v2 迁移。");
            return new SyncCapabilityState(state.Epoch, state.MigrationState);
        }, token).ConfigureAwait(false);

    /// <summary>
    /// Capability vocabulary understood by every shipped client (0.3.6 and later):
    /// <c>ready</c> means the v2 epoch is operational and writes may proceed. The
    /// storage value stays observable through <c>migrationStateDetail</c>; unknown
    /// fields are ignored by older clients.
    /// </summary>
    public static string MigrationStateForWire(string state) => state switch
    {
        "v2" or "read_only" or "conflict_pending" => "ready",
        _ => state,
    };

    /// <summary>Epoch used by item lookups and command receipts so both carry the snapshot epoch.</summary>
    public async Task<string> EpochAsync(string userId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) =>
        {
            var epoch = await connection.ScalarAsync(null,
                "SELECT epoch FROM sync_epochs WHERE user_id=$user", ct, ("$user", userId)).ConfigureAwait(false) as string;
            return epoch ?? throw new ApiException(503, "sync.migration_pending", "尚未完成受控 v2 迁移。");
        }, token).ConfigureAwait(false);

    /// <summary>
    /// Account-level sync status for the lightweight <c>GET /v1/sync/state</c> probe an offline
    /// client uses to decide whether it needs to pull. It is a single metadata read of
    /// <c>sync_epochs</c> (plus the newest change timestamp via the <c>(user_id,server_revision)</c>
    /// index); it never scans <c>sync_items</c>, builds a snapshot, or writes anything, so it is
    /// read-only and idempotent. The returned cursor is the same <c>sync_epochs.cursor</c> that
    /// <c>/v1/sync/pull</c> pages from and that successful command receipts report as
    /// <c>ackCursor</c>, so it advances in lockstep with every committed write.
    /// A fresh account with no epoch row yields an empty epoch and cursor 0 instead of
    /// provisioning a baseline (which would be a side effect); legacy accounts report the same
    /// empty/0 pair the stream hello frame uses until their controlled migration completes.
    /// </summary>
    public async Task<SyncStateView> StateAsync(string userId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) =>
        {
            var row = await connection.SingleAsync(null, """
                SELECT e.epoch,e.migration_state,e.cursor,
                       (SELECT c.created_at FROM sync_changes c WHERE c.user_id=e.user_id ORDER BY c.server_revision DESC LIMIT 1) AS last_change_at
                FROM sync_epochs e WHERE e.user_id=$user
                """, r => new EpochStateRow(r.Str("epoch"), r.Str("migration_state"), r.Long("cursor"), r.LongOrNull("last_change_at")), ct, ("$user", userId)).ConfigureAwait(false);
            if (row is null || row.MigrationState == "legacy") return new SyncStateView(string.Empty, 0, null);
            return new SyncStateView(row.Epoch, row.Cursor, row.LastChangeAt is { } at ? TimeFormat.Iso(at) : null);
        }, token).ConfigureAwait(false);

    public async Task<SyncPullResult> PullV2Async(string userId, string deviceId, long cursor, int limit, string? epoch, CancellationToken token)
    {
        if (cursor < 0) throw new ApiException(400, "sync.invalid_cursor", "同步游标无效。");
        limit = Math.Clamp(limit, 1, MaxPageSize);
        return await database.EnsureTransactionAsync(async (connection, tx, ct) =>
        {
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            if ((epoch is not null && epoch != state.Epoch) || cursor < state.Floor || cursor > state.Cursor)
                throw new ApiException(409, "sync.cursor_invalid", "同步游标已失效，请获取自包含 v2 快照。",
                    new { requiresSnapshot = true, epoch = state.Epoch, floor = state.Floor });
            var rows = await connection.QueryAsync(tx, """
                SELECT server_revision AS seq,server_revision,kind,item_key,deleted,payload_json,device_id,origin_operation_id,epoch,created_at
                FROM sync_changes WHERE user_id=$user AND server_revision>$cursor ORDER BY server_revision LIMIT $limit
                """, r => new PageChange(r.Long("seq").ToString(CultureInfo.InvariantCulture), r.Long("server_revision"), r.Str("kind"), r.Str("item_key"), r.Flag("deleted"),
                    V2State.Parse(r.NullableStr("payload_json")), r.Str("device_id"), TimeFormat.Iso(r.Long("created_at")), r.NullableStr("origin_operation_id"), r.NullableStr("epoch") ?? "ready"), ct, ("$user", userId), ("$cursor", cursor), ("$limit", limit)).ConfigureAwait(false);
            var next = rows.Count == 0 ? cursor : long.Parse(rows[^1].Cursor, CultureInfo.InvariantCulture);
            foreach (var row in rows)
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
                    VALUES($user,$device,$kind,$key,$revision,$deleted,$payload)
                    ON CONFLICT(user_id,device_id,kind,item_key) DO NOTHING
                    """, ct, ("$user", userId), ("$device", deviceId), ("$kind", row.Kind), ("$key", row.Key), ("$revision", row.ServerRevision),
                    ("$deleted", row.Deleted ? 1 : 0), ("$payload", row.Payload?.GetRawText())).ConfigureAwait(false);
            return new SyncPullResult(rows, next, rows.Count == limit, state.Floor, state.Epoch);
        }, token).ConfigureAwait(false);
    }

    public async Task<SyncPullResult> PullAsync(string userId, long cursor, int limit, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) =>
        {
            var rows = await connection.QueryAsync(null, """
                SELECT seq,server_revision,kind,item_key,deleted,payload_json,device_id,origin_operation_id,created_at,epoch
                FROM sync_changes WHERE user_id=$user AND server_revision>$cursor ORDER BY server_revision LIMIT $limit
                """, r => new PageChange(r.Long("seq").ToString(CultureInfo.InvariantCulture), r.Long("server_revision"), r.Str("kind"), r.Str("item_key"), r.Flag("deleted"),
                    V2State.Parse(r.NullableStr("payload_json")), r.Str("device_id"), TimeFormat.Iso(r.Long("created_at")), r.NullableStr("origin_operation_id"), r.NullableStr("epoch") ?? "ready"), ct, ("$user", userId), ("$cursor", cursor), ("$limit", Math.Clamp(limit, 1, MaxPageSize))).ConfigureAwait(false);
            return new SyncPullResult(rows, rows.Count == 0 ? cursor : long.Parse(rows[^1].Cursor, CultureInfo.InvariantCulture), rows.Count == limit, 0, "legacy");
        }, token).ConfigureAwait(false);

    public Task<CurrentItemDto?> CurrentItemAsync(string userId, string kind, string key, CancellationToken token) =>
        database.ReadTransactionAsync(async (connection, tx, ct) =>
        {
            var normalized = LegacyKey(kind, key);
            var storedKey = await connection.ScalarAsync(tx, """
                SELECT item_key FROM sync_items WHERE user_id=$user AND kind=$kind AND
                    (item_key=$key OR ($kind='task' AND lower(CASE WHEN lower(substr(item_key,1,5))='task.' THEN substr(item_key,6) ELSE item_key END)=$key))
                ORDER BY server_revision DESC LIMIT 1
                """, ct, ("$user", userId), ("$kind", kind), ("$key", normalized)).ConfigureAwait(false) as string;
            return storedKey is null ? null : await V2State.CurrentAsync(connection, tx, userId, kind, storedKey, ct).ConfigureAwait(false);
        }, token);

    public async Task<IReadOnlyList<SyncConflict>> MigrationConflictsAsync(string userId, CancellationToken token) =>
        await database.ReadAsync(async (connection, ct) => await connection.QueryAsync(null, """
            SELECT c.id,c.kind,c.item_key,c.base_server_revision,c.local_payload_json,c.local_client_revision,c.source,c.provenance_json,
                i.server_revision AS current_revision,i.deleted AS current_deleted,i.payload_json AS current_payload
            FROM sync_migration_conflicts c LEFT JOIN sync_items i ON i.user_id=c.user_id AND i.kind=c.kind AND i.item_key=c.item_key
            WHERE c.user_id=$user AND c.status='pending' ORDER BY c.created_at,c.kind,c.item_key
            """, r => new SyncConflict(r.Str("kind"), r.Str("item_key"), r.Long("base_server_revision"),
                r.IsDBNull(r.GetOrdinal("current_revision")) ? null : new CurrentItemDto(r.Str("kind"), r.Str("item_key"), r.Long("current_revision"), r.Flag("current_deleted"), V2State.Parse(r.NullableStr("current_payload")), []),
                r.Str("source"), r.NullableStr("provenance_json"), r.Str("id"), V2State.Parse(r.NullableStr("local_payload_json")), r.Long("local_client_revision")), ct, ("$user", userId)).ConfigureAwait(false), token).ConfigureAwait(false);

    public async Task<SyncStreamState> StreamStateAsync(string userId, CancellationToken token)
    {
        var capabilities = await CapabilitiesAsync(userId, token).ConfigureAwait(false);
        if (capabilities.MigrationState == "legacy") return new SyncStreamState(string.Empty, 0);
        var cursor = await database.ReadAsync(async (connection, ct) =>
            (await V2State.TryLoadAsync(connection, null, userId, ct).ConfigureAwait(false))?.Cursor ?? 0, token).ConfigureAwait(false);
        return new SyncStreamState(capabilities.Epoch, cursor);
    }

    public async Task<MigrationResult> ImportAsync(string userId, BackupSnapshot snapshot, CancellationToken token)
    {
        var archiveId = snapshot.Manifest.SnapshotId;
        // The quarantining PUT stored the real uploader device in legacy_backup_archives.device_id;
        // LoadLegacyArchiveAsync surfaces it as Manifest.BaseSnapshotId. The archive body's own
        // baseSnapshotId is always null for desktop uploads, so deriving from it would throw.
        var deviceId = V2Validation.DeviceId(snapshot.Manifest.BaseSnapshotId ?? "legacy-import");
        var items = snapshot.Items.Select(NormalizeArchiveItem).ToArray();
        if (items.Select(item => (item.Kind, item.Key)).Distinct().Count() != items.Length)
            throw new ApiException(400, "backup.archive_invalid", "归档包含重复项目键，未执行迁移。");
        var outcome = await database.WriteAsync(async (connection, tx, ct) =>
        {
            var saved = await connection.ScalarAsync(tx, "SELECT import_state FROM legacy_backup_archives WHERE id=$id AND user_id=$user", ct,
                ("$id", archiveId), ("$user", userId)).ConfigureAwait(false) as string;
            if (saved is null) throw new ApiException(404, "backup.archive_not_found", "legacy 备份归档不存在。");
            if (saved != "pending")
            {
                var replayed = JsonSerializer.Deserialize<MigrationResult>(saved, V2Json.Options)!;
                return new ImportOutcome(replayed, replayed.Epoch, 0, []);
            }

            var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
            await V2State.EstablishBaselineAsync(connection, tx, userId, deviceId, now, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            var cursor = state.Cursor;
            var migratedKeys = new HashSet<string>(StringComparer.Ordinal);
            // A historical (pre-v2) backup is only a review source when its stored content
            // digest still matches the item rows. A tampered or half-written backup is skipped
            // so corrupt payloads never become migration candidates.
            var historical = await LoadVerifiedHistoricalItemsAsync(connection, tx, userId, ct).ConfigureAwait(false);
            // An item present only in a historical backup remains a review candidate.
            foreach (var (sourceId, item) in historical)
            {
                var current = await FindItemAsync(connection, tx, userId, item, ct).ConfigureAwait(false);
                if (!SamePayload(current, item))
                    await RecordCandidateAsync(connection, tx, userId, item, current, current is null ? "legacy_snapshot" : "legacy_ambiguous", sourceId, now, ct).ConfigureAwait(false);
            }

            var imported = 0;
            var unchanged = 0;
            foreach (var item in items)
            {
                var current = await FindItemAsync(connection, tx, userId, item, ct).ConfigureAwait(false);
                if (SamePayload(current, item)) { unchanged++; continue; }
                if (current is null && CanRegister(item) && !await V2State.HasPendingMigrationAsync(connection, tx, userId, item.Kind, item.Key, ct).ConfigureAwait(false))
                {
                    await MigrateItemAsync(connection, tx, userId, deviceId, item, archiveId, state.Epoch, ++cursor, now, ct).ConfigureAwait(false);
                    migratedKeys.Add(item.Key);
                    imported++;
                }
                else
                    await RecordCandidateAsync(connection, tx, userId, item, current, "legacy_desktop", archiveId, now, ct).ConfigureAwait(false);
            }
            if (cursor != state.Cursor)
                await V2State.RecordProgressAsync(connection, tx, userId, deviceId, cursor, now, ct).ConfigureAwait(false);
            var conflicts = (int)await V2State.PendingMigrationsAsync(connection, tx, userId, ct).ConfigureAwait(false);
            if (conflicts > 0)
                await connection.ExecuteAsync(tx, "UPDATE sync_epochs SET migration_state='conflict_pending' WHERE user_id=$user", ct, ("$user", userId)).ConfigureAwait(false);
            var result = new MigrationResult(state.Epoch, imported, conflicts, unchanged);
            await connection.ExecuteAsync(tx, "UPDATE legacy_backup_archives SET import_state=$result WHERE id=$id AND user_id=$user", ct,
                ("$id", archiveId), ("$user", userId), ("$result", JsonSerializer.Serialize(result, V2Json.Options))).ConfigureAwait(false);
            return new ImportOutcome(result, state.Epoch, cursor, [.. migratedKeys]);
        }, token).ConfigureAwait(false);

        if (outcome.Keys.Length > 0)
        {
            stream.BroadcastChange(userId, outcome.Epoch, outcome.Cursor, outcome.Keys, deviceId, timeProvider.GetUtcNow());
        }

        return outcome.Result;
    }

    private sealed record ImportOutcome(MigrationResult Result, string Epoch, long Cursor, string[] Keys);

    private sealed record EpochStateRow(string Epoch, string MigrationState, long Cursor, long? LastChangeAt);

    internal static string LegacyKey(string kind, string key) => kind == V2Validation.TaskKind
        ? V2Validation.TaskId(default, key, true).ToLowerInvariant() : key;

    /// <summary>
    /// Reads the newest legacy backup and returns its items only when the recomputed
    /// content digest still matches the stored <c>backups.content_sha256</c>. Uses the same
    /// canonical encoding the v1 writer used (<see cref="JsonCanonicalizer"/> payloads folded
    /// into the same <c>{"items":[...]}</c> envelope, sorted by kind/key ordinal). On mismatch
    /// the backup is skipped with a diagnostic log so a tampered backup never reaches review.
    /// Unreadable payload JSON follows the same skip path instead of failing the import.
    /// </summary>
    private async Task<IReadOnlyList<(string Id, BackupItem Item)>> LoadVerifiedHistoricalItemsAsync(
        SqliteConnection connection, SqliteTransaction tx, string userId, CancellationToken token)
    {
        var header = await connection.SingleAsync(tx, """
            SELECT id,content_sha256 FROM backups WHERE user_id=$user ORDER BY created_at DESC,id DESC LIMIT 1
            """, r => new HistoricalBackupHeader(r.Str("id"), r.Str("content_sha256")), token, ("$user", userId)).ConfigureAwait(false);
        if (header is null) return [];

        var rows = await connection.QueryAsync(tx, """
            SELECT kind,item_key,revision,payload_json FROM backup_items WHERE backup_id=$id
            """, r => new HistoricalBackupItem(r.Str("kind"), r.Str("item_key"), r.Long("revision"), r.StrOrNull("payload_json") ?? ""), token,
            ("$id", header.Id)).ConfigureAwait(false);

        var computed = TryComputeLegacyContentHash(rows, header.Id);
        if (computed is null) return [];
        if (!string.Equals(header.ContentSha256.Trim(), computed, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "Legacy backup {BackupId} content hash mismatch (stored {StoredHash}, recomputed {ComputedHash}, {ItemCount} items); skipping its migration review candidates.",
                header.Id, header.ContentSha256, computed, rows.Count);
            return [];
        }

        return rows
            .OrderBy(row => row.Kind, StringComparer.Ordinal)
            .ThenBy(row => row.Key, StringComparer.Ordinal)
            .Select(row => (header.Id, new BackupItem(row.Kind, LegacyKey(row.Kind, row.Key), row.Revision, V2State.Parse(row.PayloadJson))))
            .ToArray();
    }

    /// <summary>
    /// Recomputes the digest without letting a corrupt historical row abort the whole import.
    /// <c>WriteRawValue(..., skipInputValidation: false)</c> throws for malformed or empty
    /// <c>payload_json</c>, so any such backup is treated exactly like a hash mismatch: the
    /// migration continues as if no valid historical backup existed. The log deliberately
    /// carries only the backup id, item count and exception type, never payload content.
    /// </summary>
    private string? TryComputeLegacyContentHash(IReadOnlyList<HistoricalBackupItem> rows, string backupId)
    {
        try
        {
            return ComputeLegacyContentHash(rows.Select(row => (row.Kind, row.Key, row.Revision, row.PayloadJson)));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            logger.LogWarning(
                "Legacy backup {BackupId} payload JSON cannot be validated ({ErrorType}, {ItemCount} items); skipping its migration review candidates.",
                backupId, ex.GetType().Name, rows.Count);
            return null;
        }
    }

    /// <summary>
    /// Recomputes the legacy content digest exactly as the retired v1 writer did: canonical
    /// payloads (already stored in <c>backup_items.payload_json</c>) folded into the
    /// <c>{"items":[{"kind","key","revision","payload"}]}</c> envelope sorted by kind/key ordinal,
    /// hashed with SHA-256 and rendered as lowercase hex. Throws when a payload is not valid
    /// JSON; callers must use <see cref="TryComputeLegacyContentHash"/> on stored rows.
    /// </summary>
    public static string ComputeLegacyContentHash(IEnumerable<(string Kind, string Key, long Revision, string PayloadJson)> items)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("items");
            foreach (var item in items.OrderBy(row => row.Kind, StringComparer.Ordinal).ThenBy(row => row.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("kind", item.Kind);
                writer.WriteString("key", item.Key);
                writer.WriteNumber("revision", item.Revision);
                writer.WritePropertyName("payload");
                writer.WriteRawValue(item.PayloadJson, skipInputValidation: false);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    private sealed record HistoricalBackupHeader(string Id, string ContentSha256);
    private sealed record HistoricalBackupItem(string Kind, string Key, long Revision, string PayloadJson);

    /// <summary>
    /// Normalizes a legacy archive item exactly the way the controlled import does, without
    /// touching storage. Used by the lazy proof backfill in the command executor.
    /// </summary>
    internal static BackupItem NormalizeArchiveItem(BackupItem item)
    {
        if (item.Kind != V2Validation.TaskKind || item.Payload.ValueKind != JsonValueKind.Object) return item;
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in item.Payload.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value))
                throw new ApiException(400, "backup.archive_invalid", "归档任务包含重复字段。");
        foreach (var name in new[] { "createdAtUtc", "updatedAtUtc", "completedAtUtc", "archivedAtUtc", "restoredAtUtc" })
        {
            if (!fields.TryGetValue(name, out var value))
            {
                if (name is not ("createdAtUtc" or "updatedAtUtc")) fields[name] = JsonSerializer.SerializeToElement<string?>(null);
            }
            else if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc))
                fields[name] = JsonSerializer.SerializeToElement(utc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        }
        fields.TryAdd("attachments", JsonSerializer.SerializeToElement(Array.Empty<object>()));
        return item with { Key = LegacyKey(item.Kind, item.Key), Payload = JsonSerializer.SerializeToElement(fields, V2Json.Options) };
    }

    private static bool CanRegister(BackupItem item)
    {
        // This archive carries metadata only. Unstaged attachments remain candidates.
        if (item.Kind == V2Validation.TaskKind && item.Payload.GetProperty("attachments") is { ValueKind: JsonValueKind.Array } attachments
            && (attachments.GetArrayLength() != 0 ||
                (item.Payload.TryGetProperty("hasAttachments", out var has) && has.ValueKind == JsonValueKind.True) ||
                (item.Payload.TryGetProperty("attachmentCount", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n > 0))) return false;
        try
        {
            const string validationId = "00000000000000000000000000000000";
            V2Validation.Validate(new(2, "legacy-import", item.Kind, item.Key, item.Payload, false, 0, item.Revision, validationId, validationId, null, []));
            return true;
        }
        catch (Exception error) when (error is ApiException or KeyNotFoundException or InvalidOperationException or ArgumentException) { return false; }
    }

    private static Task<StoredItem?> FindItemAsync(SqliteConnection connection, SqliteTransaction tx, string userId, BackupItem item, CancellationToken token) =>
        connection.SingleAsync(tx, "SELECT server_revision,deleted,payload_json FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key",
            r => new StoredItem(r.Long("server_revision"), r.Flag("deleted"), r.NullableStr("payload_json")), token,
            ("$user", userId), ("$kind", item.Kind), ("$key", item.Key));

    private static bool SamePayload(StoredItem? current, BackupItem item) =>
        current is { Deleted: false, PayloadJson: not null } && JsonElement.DeepEquals(V2State.Parse(current.PayloadJson), item.Payload);

    private static Task RecordCandidateAsync(SqliteConnection connection, SqliteTransaction tx, string userId, BackupItem item, StoredItem? current, string source, string sourceId, long now, CancellationToken token) =>
        connection.ExecuteAsync(tx, """
            INSERT INTO sync_migration_conflicts(id,user_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,local_client_revision,source,provenance_json,status,created_at)
            VALUES($id,$user,$kind,$key,$base,$authoritative,$local,$revision,$source,$provenance,'pending',$now) ON CONFLICT DO NOTHING
            """, token, ("$id", V2State.NewId()), ("$user", userId), ("$kind", item.Kind), ("$key", item.Key), ("$base", current?.ServerRevision ?? 0),
            ("$authoritative", current?.PayloadJson), ("$local", item.Payload.GetRawText()), ("$revision", item.Revision), ("$source", source),
            ("$provenance", JsonSerializer.Serialize(new { sourceId }, V2Json.Options)), ("$now", now));

    private static async Task MigrateItemAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, BackupItem item, string archiveId, string epoch, long revision, long now, CancellationToken token)
    {
        var origin = "legacy:" + archiveId;
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_items(user_id,kind,item_key,server_revision,payload_json,deleted,client_revision,device_id,updated_at,origin_operation_id,schema_version)
            VALUES($user,$kind,$key,$revision,$payload,0,$client,$device,$now,$origin,2)
            """, token, ("$user", userId), ("$kind", item.Kind), ("$key", item.Key), ("$revision", revision), ("$payload", item.Payload.GetRawText()),
            ("$client", item.Revision), ("$device", deviceId), ("$now", now), ("$origin", origin)).ConfigureAwait(false);
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_changes(user_id,server_revision,kind,item_key,deleted,payload_json,device_id,created_at,epoch,origin_operation_id,schema_version)
            VALUES($user,$revision,$kind,$key,0,$payload,$device,$now,$epoch,$origin,2)
            """, token, ("$user", userId), ("$kind", item.Kind), ("$key", item.Key), ("$revision", revision), ("$payload", item.Payload.GetRawText()),
            ("$device", deviceId), ("$now", now), ("$epoch", epoch), ("$origin", origin)).ConfigureAwait(false);
        // N21：任务版本历史已移除；导入路径不再生成历史版本，也不写入 task_version 列。
        // 该列保留只读，既有行沿用原值。
        // The uploader device consumed this item inside the same trusted migration transaction
        // (docs/sync-recovery-plan.md §6.2/6.3). Record that read proof so its pending base=0
        // commands can be bound to the imported revision; other devices get no proof here.
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
            VALUES($user,$device,$kind,$key,$revision,0,$payload)
            ON CONFLICT(user_id,device_id,kind,item_key) DO NOTHING
            """, token, ("$user", userId), ("$device", deviceId), ("$kind", item.Kind), ("$key", item.Key), ("$revision", revision),
            ("$payload", item.Payload.GetRawText())).ConfigureAwait(false);
    }
}

public sealed record SyncChangeRequest(string? DeviceId, string? Kind, string? Key, JsonElement Payload, bool? Deleted, long? BaseServerRevision, long? ClientRevision, string? IdempotencyKey);
public sealed record SyncChange(long Seq, long ServerRevision, string Kind, string Key, bool Deleted, JsonElement? Payload, string DeviceId, long CreatedAt);
public sealed record SyncPullResult(IReadOnlyList<PageChange> Changes, long Cursor, bool HasMore, long Floor, string? Epoch = null, string? SnapshotId = null);
public sealed record MigrationResult(string Epoch, int Imported, int Conflicts, int Unchanged);
public sealed record SyncStreamState(string Epoch, long Cursor);
public sealed record SyncStateView(string Epoch, long Cursor, string? LastChangeAtUtc);
