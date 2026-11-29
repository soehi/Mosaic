using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Attachments;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Whole aggregate command executor with permanent per-device receipts.</summary>
public sealed class V2CommandExecutor(Database database, TimeProvider timeProvider, IAttachmentStagingStore? staging = null)
{
    private readonly TimeProvider clock = timeProvider;
    private readonly IAttachmentStagingStore? staging = staging;

    public async Task<V2Receipt> ExecuteAsync(string userId, string deviceId, V2SyncCommand command, CancellationToken token)
    {
        V2Validation.Validate(command);
        var digest = V2Validation.Digest(command);
        var operationId = command.ClientOperationId!;
        _ = command.IdempotencyKey;
        return await database.WriteAsync(async (connection, tx, ct) =>
        {
            var old = await V2State.FindReceiptAsync(connection, tx, userId, operationId, deviceId, ct).ConfigureAwait(false);
            if (old is not null)
            {
                if (old.RequestSha256 != digest || command.IdempotencyKey != old.OperationId)
                    throw new ApiException(409, "sync.idempotency_mismatch", "operationId 已绑定不同的命令摘要。",
                        new { operationId, storedRequestSha256 = old.RequestSha256, receivedRequestSha256 = digest });
                return Receipt(old.ReceiptJson) with { Replayed = true };
            }
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            state.Items.TryGetValue(command.Kind + "\0" + command.Key, out var previous);
            if (previous is null && await connection.ScalarInt64Async(tx, """
                SELECT EXISTS(SELECT 1 FROM sync_migration_conflicts
                    WHERE user_id=$user AND kind=$kind AND item_key=$key AND status='pending')
                """, ct, ("$user", userId), ("$kind", command.Kind), ("$key", command.Key)).ConfigureAwait(false) != 0)
                throw new ApiException(409, "sync.migration_conflict", "项目只存在于旧备份中，须先确认迁移候选。");
            var baseRevision = command.BaseServerRevision!.Value;
            var tombstone = previous is not null && await IsTombstoneAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
            if (baseRevision > state.Cursor || (previous is null && baseRevision != 0) || (tombstone && previous!.ServerRevision != baseRevision))
                throw new ApiException(409, "sync.epoch_floor_mismatch", "本地基准版本已失效，请拉取后重建。");
            var proof = command.BaseProof;
            var proofValid = false;
            var migrationProof = false;
            if (proof is not null)
                proofValid = await ValidateProofAsync(connection, tx, userId, deviceId, proof, command.Kind!, command.Key!, baseRevision, ct).ConfigureAwait(false);
            else if (baseRevision == 0 && previous is null) proofValid = true;
            else if (baseRevision == 0 && previous is not null &&
                await HasMigrationReadProofAsync(connection, tx, userId, deviceId, command.Kind!, command.Key!, previous.ServerRevision, ct).ConfigureAwait(false))
            {
                proofValid = true;
                migrationProof = true;
            }
            // Lazy backfill for accounts migrated by a build that did not yet write read proofs
            // at import time (0.1.3). The source relationship is identical to the import-time
            // write: the archive must exist on this device, contain the normalized key, and its
            // payload must still match the authoritative row produced by that archive.
            if (!proofValid && baseRevision == 0 && proof is null && previous is not null &&
                await BackfillMigrationProofAsync(connection, tx, userId, deviceId, command.Kind!, command.Key!, previous, ct).ConfigureAwait(false))
            {
                proofValid = true;
                migrationProof = true;
            }
            if (!proofValid) throw new ApiException(409, "sync.unverified_base", "无法证明基准版本来自该设备。");

            V2Receipt result;
            // A migration read proof is bound to the exact imported row, so base=0 here means
            // "the row I uploaded", not an arbitrary stale revision. Other devices get no proof.
            var effectiveBase = migrationProof ? previous!.ServerRevision : baseRevision;
            if (previous is not null && effectiveBase != previous.ServerRevision)
            {
                var current = await V2State.CurrentAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
                throw new ApiException(409, "sync.conflict", "同步冲突。", new
                {
                    protocol = 2, operationId, requestSha256 = digest, baseServerRevision = baseRevision,
                    current = new { current.Kind, current.Key, current.ServerRevision, current.Deleted, current.Payload, current.Attachments },
                });
            }
            {
                var mainRevision = state.Cursor + 1;
                var changes = await AttachmentsAsync(connection, tx, userId, command, previous?.ServerRevision ?? 0, mainRevision, ct).ConfigureAwait(false);
                var payload = command.Deleted ? null : command.Payload.GetRawText();
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_items(user_id,kind,item_key,server_revision,payload_json,deleted,client_revision,device_id,updated_at,origin_operation_id,schema_version)
                    VALUES($user,$kind,$key,$mainRevision,$payload,$deleted,$client,$device,$now,$operation,2)
                    ON CONFLICT(user_id,kind,item_key) DO UPDATE SET
                        server_revision=excluded.server_revision,payload_json=excluded.payload_json,
                        deleted=excluded.deleted,client_revision=excluded.client_revision,device_id=excluded.device_id,
                        updated_at=excluded.updated_at,origin_operation_id=excluded.origin_operation_id,schema_version=2
                    """, ct, ("$user", userId), ("$kind", command.Kind), ("$key", command.Key), ("$mainRevision", mainRevision),
                    ("$payload", payload), ("$deleted", command.Deleted ? 1 : 0), ("$client", command.ClientRevision),
                    ("$device", deviceId), ("$now", now), ("$operation", operationId)).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_changes(user_id,server_revision,kind,item_key,deleted,payload_json,device_id,created_at,epoch,origin_operation_id,schema_version)
                    VALUES($user,$mainRevision,$kind,$key,$deleted,$payload,$device,$now,$epoch,$operation,2)
                    """, ct, ("$user", userId), ("$mainRevision", mainRevision), ("$kind", command.Kind), ("$key", command.Key),
                    ("$deleted", command.Deleted ? 1 : 0), ("$payload", payload), ("$device", deviceId), ("$now", now), ("$epoch", state.Epoch), ("$operation", operationId)).ConfigureAwait(false);
                await V2State.RecordProgressAsync(connection, tx, userId, deviceId, mainRevision, now, ct).ConfigureAwait(false);
                await ReadProofAsync(connection, tx, userId, deviceId, command, mainRevision, payload, ct).ConfigureAwait(false);
                changes.Add(new PageChange(mainRevision.ToString(CultureInfo.InvariantCulture), mainRevision, command.Kind!, command.Key!, command.Deleted, command.Deleted ? null : command.Payload, deviceId, TimeFormat.Iso(now), operationId, state.Epoch));
                var ack = changes[^1].Cursor;
                var currentItem = await V2State.CurrentAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
                result = new V2Receipt(operationId, digest, "applied", mainRevision, ack, ack, currentItem, changes);
            }
            var receipt = JsonSerializer.Serialize(result, V2Json.Options);
            await connection.ExecuteAsync(tx, """
                INSERT INTO sync_commands(user_id,operation_id,device_id,base_server_revision,base_proof_json,kind,item_key,request_sha256,outcome,server_revision,receipt_json,created_at)
                VALUES($user,$operation,$device,$base,$proof,$kind,$key,$digest,$outcome,$mainRevision,$receipt,$now)
                """, ct, ("$user", userId), ("$operation", operationId), ("$device", deviceId), ("$base", baseRevision),
                ("$proof", JsonSerializer.Serialize(proof, V2Json.Options)), ("$kind", command.Kind), ("$key", command.Key), ("$digest", digest),
                ("$outcome", result.Outcome), ("$mainRevision", result.ServerRevision), ("$receipt", receipt), ("$now", clock.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
            return result;
        }, token).ConfigureAwait(false);
    }

    public async Task<V2Receipt> ReceiptAsync(string userId, string operationId, CancellationToken token) =>
        await database.ReadTransactionAsync(async (connection, tx, ct) =>
        {
            var receipt = await connection.ScalarAsync(tx, "SELECT receipt_json FROM sync_commands WHERE user_id=$user AND operation_id=$operation", ct, ("$user", userId), ("$operation", operationId)).ConfigureAwait(false) as string;
            return receipt is null ? throw new ApiException(404, "sync.command_not_found", "找不到该 operationId 的回执。") : Receipt(receipt);
        }, token).ConfigureAwait(false);

    private static V2Receipt Receipt(string json) => JsonSerializer.Deserialize<V2Receipt>(json, V2Json.Options) ?? throw new InvalidOperationException("Corrupt receipt.");
    private static Task ReadProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, V2SyncCommand command, long revision, string? payload, CancellationToken token) =>
        connection.ExecuteAsync(tx, """
            INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
            VALUES($user,$device,$kind,$key,$revision,$deleted,$payload)
            ON CONFLICT(user_id,device_id,kind,item_key) DO UPDATE SET server_revision=excluded.server_revision,deleted=excluded.deleted,payload_json=excluded.payload_json
            """, token, ("$user", userId), ("$device", deviceId), ("$kind", command.Kind), ("$key", command.Key),
            ("$revision", revision), ("$deleted", command.Deleted ? 1 : 0), ("$payload", payload));

    private static async Task<bool> IsTombstoneAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string kind, string key, CancellationToken token) =>
        await connection.ScalarInt64Async(tx, "SELECT deleted FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key", token,
            ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false) == 1;

    /// <summary>
    /// A legacy import binds its read proof to the archive uploader only. A base=0 command from
    /// that same device may therefore overwrite the imported row; another device has no proof
    /// and must pull first (docs/sync-recovery-plan.md §6.2/6.3).
    /// </summary>
    private static async Task<bool> HasMigrationReadProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, string kind, string key, long currentRevision, CancellationToken token) =>
        await connection.ScalarInt64Async(tx, """
            SELECT COUNT(*) FROM sync_read_proofs
            WHERE user_id=$user AND device_id=$device AND kind=$kind AND item_key=$key
              AND server_revision=$revision AND deleted=0
            """, token, ("$user", userId), ("$device", deviceId), ("$kind", kind), ("$key", key), ("$revision", currentRevision)).ConfigureAwait(false) > 0;

    /// <summary>
    /// Repairs a missing import-time read proof inside the command transaction. The proof is
    /// granted only when an already-imported archive belonging to this device still carries the
    /// exact authoritative row: matching normalized key, origin "legacy:&lt;archiveId&gt;" and
    /// payload. Accounts migrated by 0.1.3 never wrote the proof at import time and can no longer
    /// re-trigger import (epoch is already v2), so this is the only safe convergence path.
    /// </summary>
    private static async Task<bool> BackfillMigrationProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, string kind, string key, CurrentState current, CancellationToken token)
    {
        var authoritative = await connection.SingleAsync(tx,
            "SELECT server_revision,deleted,payload_json FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key",
            r => new StoredItem(r.Long("server_revision"), r.Flag("deleted"), r.NullableStr("payload_json")), token,
            ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false);
        if (authoritative is null || authoritative.Deleted || authoritative.PayloadJson is null) return false;
        var archives = await connection.QueryAsync(tx, """
            SELECT id,body_json FROM legacy_backup_archives
            WHERE user_id=$user AND device_id=$device AND import_state<>'pending'
            ORDER BY received_at DESC
            """, r => new ArchiveProofRow(r.Str("id"), r.Str("body_json")), token,
            ("$user", userId), ("$device", deviceId)).ConfigureAwait(false);
        Mosaic.Server.Backups.BackupItem? match = null;
        foreach (var archive in archives)
        {
            if (!string.Equals(current.OriginOperationId, "legacy:" + archive.Id, StringComparison.Ordinal)) continue;
            Mosaic.Server.Backups.BackupUploadRequest request;
            try
            {
                request = JsonSerializer.Deserialize<Mosaic.Server.Backups.BackupUploadRequest>(archive.Body, V2Json.Options)
                    ?? throw new JsonException();
            }
            catch (JsonException) { continue; }
            if (request.Items is null) continue;
            match = request.Items
                .Where(item => item is not null && string.Equals(item.Kind, kind, StringComparison.Ordinal))
                .Select(item => SyncService.NormalizeArchiveItem(new Mosaic.Server.Backups.BackupItem(item.Kind!, item.Key!, item.Revision, item.Payload)))
                .FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
            if (match is not null) break;
        }
        if (match is null) return false;
        var payload = V2State.Parse(authoritative.PayloadJson);
        if (!JsonElement.DeepEquals(payload, match.Payload)) return false;
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
            VALUES($user,$device,$kind,$key,$revision,0,$payload)
            ON CONFLICT(user_id,device_id,kind,item_key) DO UPDATE SET server_revision=excluded.server_revision,deleted=excluded.deleted,payload_json=excluded.payload_json
            """, token, ("$user", userId), ("$device", deviceId), ("$kind", kind), ("$key", key), ("$revision", current.ServerRevision),
            ("$payload", authoritative.PayloadJson)).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> ValidateProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, V2BaseProof proof, string kind, string key, long baseRevision, CancellationToken token)
    {
        if (proof.SourceOperation is not null)
        {
            if (proof.SnapshotId is not null || proof.ItemServerRevision is not null) return false;
            var source = await V2State.FindReceiptAsync(connection, tx, userId, proof.SourceOperation, deviceId, token).ConfigureAwait(false);
            if (source is null || source.Outcome != "applied") return false;
            using var doc = JsonDocument.Parse(source.ReceiptJson);
            var change = doc.RootElement.GetProperty("change");
            return doc.RootElement.GetProperty("serverRevision").GetInt64() == baseRevision
                && change.GetProperty("kind").GetString() == kind && change.GetProperty("key").GetString() == key;
        }
        if (proof.SnapshotId is null || proof.ItemServerRevision != baseRevision) return false;
        return await connection.ScalarInt64Async(tx, """
            SELECT COUNT(*) FROM sync_snapshot_items i
            INNER JOIN sync_snapshots s ON s.id=i.snapshot_id
            WHERE s.user_id=$user AND s.id=$snapshot AND i.device_id=$device
            AND i.kind=$kind AND i.item_key=$key AND i.server_revision=$revision
            """, token, ("$user", userId), ("$snapshot", proof.SnapshotId), ("$device", deviceId), ("$kind", kind),
            ("$key", key), ("$revision", baseRevision)).ConfigureAwait(false) > 0;
    }

    private async Task<List<PageChange>> AttachmentsAsync(SqliteConnection connection, SqliteTransaction tx, string userId, V2SyncCommand command, long previousRevision, long mainRevision, CancellationToken token)
    {
        var changes = new List<PageChange>();
        var taskId = V2Validation.TaskId(command.Payload, command.Key!, command.Deleted);
        var current = await connection.QueryAsync(tx, "SELECT id,server_revision,deleted FROM attachments WHERE user_id=$user AND task_id=$task", r => (r.Str("id"), r.Long("server_revision"), r.Flag("deleted")), token, ("$user", userId), ("$task", taskId)).ConfigureAwait(false);
        var expected = current.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!command.Deleted && command.Payload.ValueKind == JsonValueKind.Object && command.Payload.TryGetProperty("attachments", out var list))
            foreach (var item in list.EnumerateArray()) referenced.Add(AttachmentId(item.GetProperty("id").GetString()));
        foreach (var change in command.Attachments ?? [])
        {
            var id = AttachmentId(change.Id);
            var existing = await connection.SingleAsync(tx, "SELECT id,task_id,file_name,size_bytes,sha256,deleted,server_revision FROM attachments WHERE user_id=$user AND id=$id", r => new StageRow(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.Flag("deleted"), r.Long("server_revision")), token, ("$user", userId), ("$id", id)).ConfigureAwait(false);
            if (existing is null) throw new ApiException(409, "sync.attachment_not_staged", "附件字节尚未上传。");
            if (existing.Revision != change.BaseServerRevision)
                throw new ApiException(409, "sync.attachment_conflict", "附件基准版本不匹配。");
            if (change.Payload.ValueKind == JsonValueKind.Null)
            {
                if (!change.Deleted.HasValue || !change.Deleted.Value || !referenced.Contains(id) || existing.Deleted)
                    throw new ApiException(409, "sync.attachment_conflict", "附件删除清单不一致。");
                await connection.ExecuteAsync(tx, "UPDATE attachments SET deleted=1,server_revision=$revision,deleted_at=$now WHERE user_id=$user AND id=$id AND server_revision=$base AND deleted=0", token,
                    ("$revision", mainRevision), ("$now", clock.GetUtcNow().ToUnixTimeSeconds()), ("$user", userId), ("$id", id), ("$base", change.BaseServerRevision)).ConfigureAwait(false);
                changes.Add(AttachmentChange(new AttachmentItem(existing.Id, existing.TaskId ?? taskId, existing.FileName, existing.SizeBytes, existing.Sha256, 0, clock.GetUtcNow().ToUnixTimeSeconds()), command, mainRevision, true));
            }
            else
            {
                if (existing.Deleted || !referenced.Contains(id))
                    throw new ApiException(409, "sync.attachment_conflict", "附件未在任务完整清单中引用。");
                var fields = change.Payload.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                var fileName = fields["fileName"].GetString()!;
                var size = fields["sizeBytes"].GetInt64();
                var sha = fields["sha256"].GetString()!;
                if (size != existing.SizeBytes || sha != existing.Sha256 || existing.TaskId is not null && existing.TaskId != taskId)
                    throw new ApiException(409, "sync.attachment_conflict", "附件元数据与已上传字节不一致。");
                if (staging is not null)
                {
                    var tokenEntry = await staging.FindCommittedInTransactionAsync(connection, tx, userId, id, sha, size, token).ConfigureAwait(false);
                    if (tokenEntry is null)
                        throw new ApiException(409, "sync.attachment_not_staged", "找不到已上传附件的 staging token。");
                    await staging.CommitForSyncAsync(connection, tx, tokenEntry.Value.StagingId, existing.Revision, mainRevision, taskId, token).ConfigureAwait(false);
                }
                await connection.ExecuteAsync(tx, "UPDATE attachments SET task_id=$task,file_name=$name,server_revision=$revision,deleted=0,deleted_at=NULL,added_at_utc=$added WHERE user_id=$user AND id=$id", token,
                    ("$task", taskId), ("$name", fileName), ("$revision", mainRevision), ("$added", fields["addedAtUtc"].GetString()), ("$user", userId), ("$id", id)).ConfigureAwait(false);
                changes.Add(AttachmentChange(new AttachmentItem(existing.Id, taskId, fileName, size, sha, 0, clock.GetUtcNow().ToUnixTimeSeconds()), command, mainRevision, false));
            }
        }
        if (!command.Deleted && expected.Keys.Any(k => !referenced.Contains(k) && !(command.Attachments ?? []).Any(a => a.Deleted == true && AttachmentId(a.Id) == k)))
            throw new ApiException(409, "sync.attachment_conflict", "任务清单缺少既有附件。");
        return changes;
    }

    // Database rows store attachment ids in dashed Guid form; normalize every wire id to it
    // so payload references, change entries and stored keys compare identically.
    private static string AttachmentId(string? value) =>
        Guid.TryParse(value, out var id)
            ? id.ToString("D")
            : throw new ApiException(400, "sync.invalid", "附件 id 无效。", new { itemKey = "attachments.id", field = "attachments.id" });

    private sealed record StageRow(string Id, string? TaskId, string FileName, long SizeBytes, string Sha256, bool Deleted, long Revision);

    private static PageChange AttachmentChange(AttachmentItem item, V2SyncCommand command, long revision, bool deleted) =>
        new(revision.ToString(CultureInfo.InvariantCulture), revision, "attachment", item.Id, deleted,
            JsonSerializer.SerializeToElement(new { item.Id, item.TaskId, item.FileName, item.SizeBytes, item.Sha256, addedAtUtc = TimeFormat.Iso(item.CreatedAt) }, V2Json.Options),
            V2Validation.DeviceId(command.DeviceId), TimeFormat.Iso(item.UpdatedAt), V2Validation.OperationId(command.ClientOperationId, "clientOperationId"), "v2");

}

public sealed record StagedAttachment(string Id, string? TaskId, string Sha256, long Size, string Name, bool Deleted, long CreatedAt);
internal sealed record ArchiveProofRow(string Id, string Body);
