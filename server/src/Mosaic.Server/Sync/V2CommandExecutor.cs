using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Whole aggregate command executor with permanent per-device receipts.</summary>
public sealed class V2CommandExecutor(Database database, TimeProvider timeProvider)
{
    private readonly TimeProvider clock = timeProvider;

    public async Task<V2Receipt> ExecuteAsync(string userId, string deviceId, V2SyncCommand command, CancellationToken token)
    {
        V2Validation.Validate(command);
        var digest = V2Validation.Digest(command);
        var operationId = command.OperationId!;
        return await database.WriteAsync(async (connection, tx, ct) =>
        {
            var old = await V2State.FindReceiptAsync(connection, tx, userId, operationId, deviceId, ct).ConfigureAwait(false);
            if (old is not null)
            {
                if (old.RequestSha256 != digest)
                    throw new ApiException(409, "sync.idempotency_conflict", "operationId 已绑定不同的命令摘要。");
                return Receipt(old.ReceiptJson);
            }
            await V2State.EnsureEpochAsync(connection, tx, userId, deviceId, ct).ConfigureAwait(false);
            var state = await V2State.LoadAsync(connection, tx, userId, ct).ConfigureAwait(false);
            state.Items.TryGetValue(command.Kind + "\0" + command.Key, out var previous);
            var baseRevision = command.BaseServerRevision!.Value;
            var tombstone = previous is not null && await IsTombstoneAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
            if (baseRevision > state.Cursor || (previous is null && baseRevision != 0) || (tombstone && previous!.ServerRevision != baseRevision))
                throw new ApiException(409, "sync.epoch_floor_mismatch", "本地基准版本已失效，请拉取后重建。");
            var proof = command.BaseProof;
            var proofValid = false;
            if (proof is not null)
                proofValid = await ValidateProofAsync(connection, tx, userId, deviceId, proof, command.Kind!, command.Key!, baseRevision, ct).ConfigureAwait(false);
            else if (baseRevision == 0 && previous is null) proofValid = true;
            else if (previous is not null && previous.ServerRevision == baseRevision && previous.OriginOperationId is not null)
            {
                var origin = await V2State.FindReceiptAsync(connection, tx, userId, previous.OriginOperationId, deviceId, ct).ConfigureAwait(false);
                proofValid = origin?.Outcome == "Committed";
            }
            if (!proofValid && baseRevision > 0 && previous is not null && previous.ServerRevision == baseRevision)
                proofValid = await HasReadProofAsync(connection, tx, userId, deviceId, command.Kind!, command.Key!, baseRevision, ct).ConfigureAwait(false);
            if (!proofValid) throw new ApiException(409, "sync.base_proof_invalid", "缺少合法的逐项来源证明。");

            V2Receipt result;
            if (previous is not null && baseRevision != previous.ServerRevision)
            {
                var current = await V2State.CurrentAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
                result = new("Conflict", null, current,
                    [new SyncConflict(command.Kind!, command.Key!, baseRevision, current, command.Payload, command.ClientRevision!.Value, "v2", null)],
                    state.Cursor, state.MigrationState);
            }
            else
            {
                var revision = state.Cursor + 1;
                await AttachmentsAsync(connection, tx, userId, command, previous?.ServerRevision ?? 0, revision, ct).ConfigureAwait(false);
                var payload = command.Deleted ? null : command.Payload.GetRawText();
                var now = clock.GetUtcNow().ToUnixTimeSeconds();
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_items(user_id,kind,item_key,server_revision,payload_json,deleted,client_revision,device_id,updated_at,origin_operation_id,schema_version)
                    VALUES($user,$kind,$key,$revision,$payload,$deleted,$client,$device,$now,$operation,2)
                    ON CONFLICT(user_id,kind,item_key) DO UPDATE SET
                        server_revision=excluded.server_revision,payload_json=excluded.payload_json,
                        deleted=excluded.deleted,client_revision=excluded.client_revision,device_id=excluded.device_id,
                        updated_at=excluded.updated_at,origin_operation_id=excluded.origin_operation_id,schema_version=2
                    """, ct, ("$user", userId), ("$kind", command.Kind), ("$key", command.Key), ("$revision", revision),
                    ("$payload", payload), ("$deleted", command.Deleted ? 1 : 0), ("$client", command.ClientRevision),
                    ("$device", deviceId), ("$now", now), ("$operation", operationId)).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_changes(user_id,server_revision,kind,item_key,deleted,payload_json,device_id,created_at,epoch,origin_operation_id,schema_version)
                    VALUES($user,$revision,$kind,$key,$deleted,$payload,$device,$now,$epoch,$operation,2)
                    """, ct, ("$user", userId), ("$revision", revision), ("$kind", command.Kind), ("$key", command.Key),
                    ("$deleted", command.Deleted ? 1 : 0), ("$payload", payload), ("$device", deviceId), ("$now", now), ("$epoch", state.Epoch), ("$operation", operationId)).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, """
                    INSERT INTO sync_cursors(user_id,device_id,cursor,updated_at) VALUES($user,$device,$cursor,$now)
                    ON CONFLICT(user_id,device_id) DO UPDATE SET cursor=excluded.cursor,updated_at=excluded.updated_at
                    """, ct, ("$user", userId), ("$device", deviceId), ("$cursor", revision), ("$floor", state.Floor), ("$now", now)).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, "UPDATE sync_epochs SET cursor=$cursor WHERE user_id=$user", ct, ("$user", userId), ("$cursor", revision)).ConfigureAwait(false);
                await ReadProofAsync(connection, tx, state.Epoch, userId, deviceId, command, revision, payload, ct).ConfigureAwait(false);
                var current = await V2State.CurrentAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
                result = new("Committed", revision, current, [], revision, state.MigrationState);
            }
            result = result with { Conflicts = result.Conflicts ?? [] };
            var receipt = JsonSerializer.Serialize(result, V2Json.Options);
            await connection.ExecuteAsync(tx, """
                INSERT INTO sync_commands(user_id,operation_id,device_id,base_server_revision,base_proof_json,kind,item_key,request_sha256,outcome,server_revision,receipt_json,created_at)
                VALUES($user,$operation,$device,$base,$proof,$kind,$key,$digest,$outcome,$revision,$receipt,$now)
                """, ct, ("$user", userId), ("$operation", operationId), ("$device", deviceId), ("$base", baseRevision),
                ("$proof", JsonSerializer.Serialize(proof, V2Json.Options)), ("$kind", command.Kind), ("$key", command.Key), ("$digest", digest),
                ("$outcome", result.Outcome), ("$revision", result.ServerRevision), ("$receipt", receipt), ("$now", clock.GetUtcNow().ToUnixTimeSeconds())).ConfigureAwait(false);
            return result;
        }, token).ConfigureAwait(false);
    }

    public async Task<V2Receipt> ReceiptAsync(string userId, string operationId, CancellationToken token) =>
        await database.ReadTransactionAsync(async (connection, tx, ct) =>
        {
            var receipt = await connection.ScalarAsync(tx, "SELECT receipt_json FROM sync_commands WHERE user_id=$user AND operation_id=$operation", ct, ("$user", userId), ("$operation", operationId)).ConfigureAwait(false) as string;
            return receipt is null ? throw new ApiException(404, "sync.operation_not_found", "找不到该 operationId 的回执。") : Receipt(receipt);
        }, token).ConfigureAwait(false);

    private static V2Receipt Receipt(string json) => JsonSerializer.Deserialize<V2Receipt>(json, V2Json.Options) ?? throw new InvalidOperationException("Corrupt receipt.");
    private static Task ReadProofAsync(SqliteConnection connection, SqliteTransaction tx, string epoch, string userId, string deviceId, V2SyncCommand command, long revision, string? payload, CancellationToken token) =>
        connection.ExecuteAsync(tx, """
            INSERT INTO sync_read_proofs(user_id,device_id,kind,item_key,server_revision,deleted,payload_json)
            VALUES($user,$device,$kind,$key,$revision,$deleted,$payload)
            ON CONFLICT(user_id,device_id,kind,item_key) DO UPDATE SET server_revision=excluded.server_revision,deleted=excluded.deleted,payload_json=excluded.payload_json
            """, token, ("$snapshot", epoch + ":" + deviceId), ("$user", userId), ("$device", deviceId),
            ("$kind", command.Kind), ("$key", command.Key), ("$revision", revision), ("$deleted", command.Deleted ? 1 : 0), ("$payload", payload));

    private static async Task<bool> IsTombstoneAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string kind, string key, CancellationToken token) =>
        await connection.ScalarInt64Async(tx, "SELECT deleted FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key", token,
            ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false) == 1;

    private static async Task<bool> HasReadProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, string kind, string key, long revision, CancellationToken token) =>
        await connection.ScalarInt64Async(tx, """
            SELECT COUNT(*) FROM sync_read_proofs
            WHERE user_id=$user AND device_id=$device AND kind=$kind AND item_key=$key AND server_revision=$revision
            """, token, ("$user", userId), ("$device", deviceId), ("$kind", kind), ("$key", key), ("$revision", revision)).ConfigureAwait(false) > 0;

    private static async Task<bool> ValidateProofAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, V2BaseProof proof, string kind, string key, long baseRevision, CancellationToken token)
    {
        if (proof.SourceOperation is not null)
        {
            if (proof.SourceKind != kind || proof.SourceItemKey != key || proof.SourceServerRevision != baseRevision
                || proof.SourceDeviceId is not null && proof.SourceDeviceId != deviceId)
                return false;
            var source = await V2State.FindReceiptAsync(connection, tx, userId, proof.SourceOperation, deviceId, token).ConfigureAwait(false);
            if (source is null || source.Outcome != "Committed") return false;
            using var doc = JsonDocument.Parse(source.ReceiptJson);
            return doc.RootElement.GetProperty("serverRevision").GetInt64() == baseRevision;
        }
        if (proof.SourceSnapshotId is null || proof.SourceSnapshotSequence is null || proof.SourceKind != kind || proof.SourceServerRevision != baseRevision || proof.SourceItemKey != key)
            return false;
        return await connection.ScalarInt64Async(tx, """
            SELECT COUNT(*) FROM sync_snapshot_items i
            INNER JOIN sync_snapshots s ON s.id=i.snapshot_id
            WHERE s.user_id=$user AND s.id=$snapshot AND s.sequence=$sequence
            AND i.device_id=$device AND i.kind=$kind AND i.item_key=$key AND i.server_revision=$revision
            """, token, ("$user", userId), ("$snapshot", proof.SourceSnapshotId), ("$sequence", proof.SourceSnapshotSequence),
            ("$device", deviceId), ("$kind", kind), ("$key", key), ("$revision", baseRevision)).ConfigureAwait(false) > 0;
    }

    private async Task AttachmentsAsync(SqliteConnection connection, SqliteTransaction tx, string userId, V2SyncCommand command, long previousRevision, long revision, CancellationToken token)
    {
        var taskId = V2Validation.TaskId(command.Payload, command.Key!, command.Deleted);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in command.Attachments ?? [])
        {
            var attachment = await connection.SingleAsync(tx,
                "SELECT id,task_id,sha256,size_bytes,file_name,deleted,created_at FROM attachments WHERE id=$id AND user_id=$user",
                r => new StagedAttachment(r.Str("id"), r.NullableStr("task_id"), r.Str("sha256"), r.Long("size_bytes"), r.Str("file_name"), r.Flag("deleted"), r.Long("created_at")), token,
                ("$id", change.Id!.ToLowerInvariant()), ("$user", userId)).ConfigureAwait(false);
            if (attachment is null || !string.Equals(attachment.Sha256, change.Sha256, StringComparison.OrdinalIgnoreCase) || attachment.Size != change.SizeBytes)
                throw new ApiException(409, "sync.attachment_not_staged", "附件 bytes 未 staging 或元数据不一致。");
            if (attachment.TaskId is not null && !string.Equals(attachment.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(409, "sync.attachment_not_staged", "附件 taskId 不匹配。");
            if (change.Operation == "attach")
            {
                if (!string.Equals(attachment.Name, change.FileName, StringComparison.Ordinal) || attachment.Deleted)
                    throw new ApiException(409, "sync.attachment_not_staged", "附件文件名无效或附件已删除。");
                referenced.Add(attachment.Id);
                await connection.ExecuteAsync(tx, """
                    UPDATE attachments SET task_id=$task,server_revision=$revision,deleted=0,deleted_at=NULL,added_at_utc=$added
                    WHERE user_id=$user AND id=$id
                    """, token, ("$task", taskId), ("$revision", revision), ("$added", change.AddedAtUtc!.Value.ToString("O")), ("$user", userId), ("$id", attachment.Id)).ConfigureAwait(false);
            }
            else
            {
                if (attachment.TaskId is null) throw new ApiException(409, "sync.attachment_not_staged", "detach 附件未绑定任务。");
                await connection.ExecuteAsync(tx, "UPDATE attachments SET server_revision=$revision,deleted=1,deleted_at=$now WHERE user_id=$user AND id=$id",
                    token, ("$revision", revision), ("$now", clock.GetUtcNow().ToUnixTimeSeconds()), ("$user", userId), ("$id", attachment.Id)).ConfigureAwait(false);
            }
        }
        if (previousRevision > 0 && command.Kind == V2Validation.TaskKind)
        {
            var current = await connection.QueryAsync(tx, "SELECT id FROM attachments WHERE user_id=$user AND task_id=$task AND deleted=0", r => r.Str("id"), token, ("$user", userId), ("$task", taskId)).ConfigureAwait(false);
            if (current.Any(a => !referenced.Contains(a)))
                throw new ApiException(409, "sync.attachment_required", "任务后续提交必须显式保留或 detach 每个附件。");
        }
    }
}

public sealed record StagedAttachment(string Id, string? TaskId, string Sha256, long Size, string Name, bool Deleted, long CreatedAt);
