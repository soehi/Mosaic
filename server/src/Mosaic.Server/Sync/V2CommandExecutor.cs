using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Attachments;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>Whole aggregate command executor with permanent per-device receipts.</summary>
public sealed class V2CommandExecutor(Database database, TimeProvider timeProvider, SyncStreamHub stream, IAttachmentStagingStore? staging = null)
{
    private readonly TimeProvider clock = timeProvider;
    private readonly IAttachmentStagingStore? staging = staging;

    public async Task<V2Receipt> ExecuteAsync(string userId, string deviceId, V2SyncCommand command, CancellationToken token)
    {
        V2Validation.Validate(command);
        var digest = V2Validation.Digest(command);
        var operationId = command.ClientOperationId!;
        _ = command.IdempotencyKey;
        var receipt = await database.WriteAsync(async (connection, tx, ct) =>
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
            // Ordinary writes compare the submitted base with the account's current item revision.
            if (previous is not null && baseRevision != previous.ServerRevision)
            {
                // A queued pre-migration edit may still have base=0. Only the original imported
                // row can serve as its baseline, even if this device later reads a newer revision.
                var legacyBase = baseRevision == 0 && command.BaseProof is null
                    && await MatchesLegacyUploadAsync(connection, tx, userId, deviceId, command.Kind!, command.Key!, previous, ct).ConfigureAwait(false);
                if (!legacyBase)
                {
                    var current = await V2State.CurrentAsync(connection, tx, userId, command.Kind!, command.Key!, ct).ConfigureAwait(false);
                    throw new ApiException(409, "sync.conflict", "同步冲突。", new
                    {
                        protocol = 2, operationId, requestSha256 = digest, baseServerRevision = baseRevision,
                        current = new
                        {
                            kind = current.Kind, key = current.Key, serverRevision = current.ServerRevision,
                            deleted = current.Deleted, payload = current.Payload, attachments = current.Attachments,
                        },
                    });
                }
            }

            var mainRevision = state.Cursor + 1;
            var changes = await AttachmentsAsync(connection, tx, userId, command, previous?.ServerRevision ?? 0, mainRevision, ct).ConfigureAwait(false);
            var payload = command.Deleted ? null : command.Payload.GetRawText();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (command.Kind == V2Validation.TaskKind)
            {
                var current = previous is null ? null : await V2State.CurrentAsync(connection, tx, userId, command.Kind, command.Key!, ct).ConfigureAwait(false);
                if (current is not null && current.Deleted == command.Deleted && changes.Count == 0 &&
                    (command.Deleted || HasSameContent(current.Payload.GetValueOrDefault(), command.Payload)))
                {
                    var cursor = current.ServerRevision.ToString(CultureInfo.InvariantCulture);
                    var unchanged = new V2Receipt(operationId, digest, "applied", current.ServerRevision, cursor, cursor, current, [], Epoch: state.Epoch);
                    await ReadProofAsync(connection, tx, userId, deviceId, command, current.ServerRevision, current.Payload?.GetRawText(), ct).ConfigureAwait(false);
                    return await SaveReceiptAsync(connection, tx, userId, deviceId, command, unchanged, now, ct).ConfigureAwait(false);
                }
            }
            // N21：任务版本历史已整体移除。sync_items/sync_changes 的 task_version 列保留（只读），
            // 写入不再携带该列：既有行沿用原值，新行为 null；快照、回执与增量均不再输出 taskVersion。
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
            var result = new V2Receipt(operationId, digest, "applied", mainRevision, ack, ack, currentItem, changes, Epoch: state.Epoch);
            return await SaveReceiptAsync(connection, tx, userId, deviceId, command, result, now, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);

        if (!receipt.Replayed && receipt.Changes.Count > 0)
        {
            // Change frames carry task keys only. Attachment changes use the owning task
            // key instead of the attachment id, so one command emits the task once.
            var keys = receipt.Changes
                .Select(change => BroadcastKey(change, command))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var cursor = long.Parse(receipt.AckCursor, NumberStyles.Integer, CultureInfo.InvariantCulture);
            var epoch = receipt.Epoch ?? receipt.Changes[^1].Epoch;
            stream.BroadcastChange(userId, epoch, cursor, keys, deviceId, clock.GetUtcNow());
        }

        return receipt;
    }

    private const string AttachmentKind = "attachment";

    private static string BroadcastKey(PageChange change, V2SyncCommand command)
    {
        if (change.Kind != AttachmentKind) return change.Key;
        if (change.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("taskId", out var taskId)
            && taskId.ValueKind == JsonValueKind.String)
        {
            return SyncStreamHub.TaskKey(taskId.GetString());
        }

        return SyncStreamHub.TaskKey(V2Validation.TaskId(command.Payload, command.Key!, command.Deleted));
    }

    private static async Task<V2Receipt> SaveReceiptAsync(SqliteConnection connection, SqliteTransaction tx, string userId,
        string deviceId, V2SyncCommand command, V2Receipt receipt, long now, CancellationToken token)
    {
        await connection.ExecuteAsync(tx, """
            INSERT INTO sync_commands(user_id,operation_id,device_id,base_server_revision,base_proof_json,kind,item_key,request_sha256,outcome,server_revision,receipt_json,created_at)
            VALUES($user,$operation,$device,$base,$proof,$kind,$key,$digest,$outcome,$revision,$receipt,$now)
            """, token, ("$user", userId), ("$operation", receipt.OperationId), ("$device", deviceId), ("$base", command.BaseServerRevision),
            ("$proof", JsonSerializer.Serialize(command.BaseProof, V2Json.Options)), ("$kind", command.Kind), ("$key", command.Key),
            ("$digest", receipt.RequestSha256), ("$outcome", receipt.Outcome), ("$revision", receipt.ServerRevision),
            ("$receipt", JsonSerializer.Serialize(receipt, V2Json.Options)), ("$now", now)).ConfigureAwait(false);
        return receipt;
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

    private static async Task<bool> MatchesLegacyUploadAsync(SqliteConnection connection, SqliteTransaction tx, string userId, string deviceId, string kind, string key, CurrentState current, CancellationToken token)
    {
        const string prefix = "legacy:";
        var origin = current.OriginOperationId;
        if (origin is null || !origin.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var archiveJson = await connection.ScalarAsync(tx, """
            SELECT body_json FROM legacy_backup_archives
            WHERE id=$archive AND user_id=$user AND device_id=$device AND import_state<>'pending'
            """, token, ("$archive", origin[prefix.Length..]), ("$user", userId), ("$device", deviceId)).ConfigureAwait(false) as string;
        if (archiveJson is null) return false;

        Mosaic.Server.Backups.BackupUploadRequest? archive;
        try { archive = JsonSerializer.Deserialize<Mosaic.Server.Backups.BackupUploadRequest>(archiveJson, V2Json.Options); }
        catch (JsonException) { return false; }
        var imported = archive?.Items
            ?.Where(item => item is not null && string.Equals(item.Kind, kind, StringComparison.Ordinal))
            .Select(item => SyncService.NormalizeArchiveItem(new Mosaic.Server.Backups.BackupItem(item.Kind!, item.Key!, item.Revision, item.Payload)))
            .FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
        if (imported is null) return false;

        var authoritative = await connection.ScalarAsync(tx, """
            SELECT payload_json FROM sync_items WHERE user_id=$user AND kind=$kind AND item_key=$key AND deleted=0
            """, token, ("$user", userId), ("$kind", kind), ("$key", key)).ConfigureAwait(false) as string;
        return authoritative is not null && JsonElement.DeepEquals(V2State.Parse(authoritative), imported.Payload);
    }

    private async Task<List<PageChange>> AttachmentsAsync(SqliteConnection connection, SqliteTransaction tx, string userId, V2SyncCommand command, long previousRevision, long mainRevision, CancellationToken token)
    {
        var changes = new List<PageChange>();
        var taskId = V2Validation.TaskId(command.Payload, command.Key!, command.Deleted);
        var current = await connection.QueryAsync(tx, "SELECT id,server_revision,deleted FROM attachments WHERE user_id=$user AND task_id=$task", r => (r.Str("id"), r.Long("server_revision"), r.Flag("deleted")), token, ("$user", userId), ("$task", taskId)).ConfigureAwait(false);
        // A deletion is checked against the attachments that were live before this command; the
        // submitted list already omits the deleted entry, so it cannot be the source for that check.
        var live = current.Where(x => !x.Item3).Select(x => x.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!command.Deleted && command.Payload.ValueKind == JsonValueKind.Object && command.Payload.TryGetProperty("attachments", out var list))
            foreach (var item in list.EnumerateArray()) referenced.Add(AttachmentId(item.GetProperty("id").GetString()));
        var deleting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in command.Attachments ?? [])
        {
            var id = AttachmentId(change.Id);
            var existing = await connection.SingleAsync(tx, "SELECT id,task_id,file_name,size_bytes,sha256,deleted,server_revision FROM attachments WHERE user_id=$user AND id=$id", r => new StageRow(r.Str("id"), r.NullableStr("task_id"), r.Str("file_name"), r.Long("size_bytes"), r.Str("sha256"), r.Flag("deleted"), r.Long("server_revision")), token, ("$user", userId), ("$id", id)).ConfigureAwait(false);
            if (existing is null) throw new ApiException(409, "sync.attachment_not_staged", "附件字节尚未上传。");
            if (existing.Revision != change.BaseServerRevision)
                throw new ApiException(409, "sync.attachment_conflict", "附件基准版本不匹配。");
            if (change.Payload.ValueKind == JsonValueKind.Null)
            {
                if (!change.Deleted.HasValue || !change.Deleted.Value || !live.Contains(id) || existing.Deleted)
                    throw new ApiException(409, "sync.attachment_conflict", "附件删除清单不一致。");
                await connection.ExecuteAsync(tx, "UPDATE attachments SET deleted=1,server_revision=$revision,deleted_at=$now WHERE user_id=$user AND id=$id AND server_revision=$base AND deleted=0", token,
                    ("$revision", mainRevision), ("$now", clock.GetUtcNow().ToUnixTimeSeconds()), ("$user", userId), ("$id", id), ("$base", change.BaseServerRevision)).ConfigureAwait(false);
                deleting.Add(id);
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
                    await staging.PublishForSyncAsync(connection, tx, userId, id, sha, size, taskId, existing.Revision, mainRevision, token).ConfigureAwait(false);
                await connection.ExecuteAsync(tx, "UPDATE attachments SET task_id=$task,file_name=$name,server_revision=$revision,deleted=0,deleted_at=NULL,added_at_utc=$added WHERE user_id=$user AND id=$id", token,
                    ("$task", taskId), ("$name", fileName), ("$revision", mainRevision), ("$added", fields["addedAtUtc"].GetString()), ("$user", userId), ("$id", id)).ConfigureAwait(false);
                changes.Add(AttachmentChange(new AttachmentItem(existing.Id, taskId, fileName, size, sha, 0, clock.GetUtcNow().ToUnixTimeSeconds()), command, mainRevision, false));
            }
        }
        if (!command.Deleted && current.Any(row => !row.Item3 && !referenced.Contains(row.Item1) && !deleting.Contains(row.Item1)))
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

    // N21：版本历史移除后，重复写入判等（内容未变则回放原回执）仍需忽略 revision/时间戳等
    // 每次写入都会变化的字段，因此把原先 TaskVersionHistory 内的规整逻辑收进命令执行器。
    private static bool HasSameContent(JsonElement current, JsonElement submitted)
    {
        if (current.ValueKind != JsonValueKind.Object || submitted.ValueKind != JsonValueKind.Object)
            return JsonElement.DeepEquals(current, submitted);
        return JsonElement.DeepEquals(Content(current), Content(submitted));
    }

    private static JsonElement Content(JsonElement payload)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in payload.EnumerateObject())
        {
            if (field.Name is "revision" or "updatedAtUtc" or "attachmentCount" or "hasAttachments") continue;
            fields[field.Name] = field.Name switch
            {
                "id" => NormalizeId(field.Value),
                "createdAtUtc" or "completedAtUtc" or "archivedAtUtc" or "restoredAtUtc" => NormalizeDate(field.Value),
                "attachments" when field.Value.ValueKind == JsonValueKind.Array => JsonSerializer.SerializeToElement(
                    field.Value.EnumerateArray().Select(AttachmentContent)
                        .OrderBy(attachment => attachment.GetProperty("id").GetString(), StringComparer.Ordinal)),
                _ => field.Value,
            };
        }
        var nullValue = V2State.Parse(null);
        foreach (var date in new[] { "completedAtUtc", "archivedAtUtc", "restoredAtUtc" }) fields.TryAdd(date, nullValue);
        fields.TryAdd("attachments", JsonSerializer.SerializeToElement(Array.Empty<object>()));
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement AttachmentContent(JsonElement value)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name == "serverRevision") continue;
            fields[field.Name] = field.Name switch
            {
                "id" or "taskId" => NormalizeId(field.Value),
                "addedAtUtc" => NormalizeDate(field.Value),
                _ => field.Value,
            };
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement NormalizeId(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id)
            ? JsonSerializer.SerializeToElement(id.ToString("D")) : value;

    private static JsonElement NormalizeDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? JsonSerializer.SerializeToElement(date.UtcDateTime) : value;

}

public sealed record StagedAttachment(string Id, string? TaskId, string Sha256, long Size, string Name, bool Deleted, long CreatedAt);
