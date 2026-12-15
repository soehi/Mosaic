using System.Globalization;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Tasks.Sqlite.Internal;

/// <summary>Adapter over the task transaction store, exposed through Tasks.Contracts only.</summary>
internal sealed class SqliteTaskSyncRepository(IDatabaseSession database) : ITaskSyncApi, ILocalSyncStore, ISyncOutboxQuarantine, ISyncOutboxRetry
{
    Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ITaskSyncApi.ExportAsync(CancellationToken cancellationToken) => ListItemsAsync(cancellationToken);
    Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ITaskSyncApi.PendingAsync(CancellationToken cancellationToken) => ListPendingAsync(cancellationToken);
    Task<OperationResult<long>> ITaskSyncApi.CursorAsync(CancellationToken cancellationToken) => GetCursorAsync(cancellationToken);
    Task<OperationResult<string?>> ITaskSyncApi.EpochAsync(CancellationToken cancellationToken) => GetEpochAsync(cancellationToken);
    Task<OperationResult> ITaskSyncApi.ApplyAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken) => ApplyChangesAsync(records, cursor, epoch, snapshotId, cancellationToken);
    async Task<OperationResult> ITaskSyncApi.ReplaceAllAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, CancellationToken cancellationToken)
    {
        // legacy 换库入口不带游标：沿用当前游标，避免把已前进的同步位置重置回 0。
        var cursor = await GetCursorAsync(cancellationToken).ConfigureAwait(false);
        return cursor.IsSuccess
            ? await ReplaceSnapshotAsync(records, epoch, cursor.Value, cancellationToken).ConfigureAwait(false)
            : OperationResult.Failure(cursor.Error!);
    }

    private const string SyncStateColumns = "task_id,server_revision,deleted,payload_json,source_operation,base_proof_json,snapshot_id";

    public async Task<OperationResult<IReadOnlyList<TaskSyncRecord>>> ListItemsAsync(CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new($"SELECT {SyncStateColumns} FROM task_sync_state ORDER BY task_id"), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(result.Error!);
        var items = new List<TaskSyncRecord>();
        foreach (var row in result.Value)
        {
            var task = ParseTask(row.String("payload_json"));
            var attachments = await AttachmentsAsync(task.Id, cancellationToken).ConfigureAwait(false);
            if (!attachments.IsSuccess) return OperationResult<IReadOnlyList<TaskSyncRecord>>.Failure(attachments.Error!);
            items.Add(ReadRecord(row, task, attachments.Value));
        }
        return OperationResult<IReadOnlyList<TaskSyncRecord>>.Success(items.AsReadOnly());
    }

    public async Task<OperationResult<IReadOnlyList<TaskSyncPending>>> ListPendingAsync(CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new("""
            SELECT operation_id,kind,item_key,command_json,base_proof_json,attempts,created_at,
                   deleted,frozen_command_json,frozen_account
            FROM sync_outbox ORDER BY sequence
            """), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<IReadOnlyList<TaskSyncPending>>.Failure(result.Error!);
        return OperationResult<IReadOnlyList<TaskSyncPending>>.Success(result.Value.Select(row => new TaskSyncPending(
            row.String("operation_id"), row.String("kind"), row.String("item_key"), row.String("command_json"),
            row.NullableString("base_proof_json"), (int)row.Int64("attempts"), DateTimeOffset.Parse(row.String("created_at"), CultureInfo.InvariantCulture),
            row.Int64("deleted") == 1, row.NullableString("frozen_command_json"), row.NullableString("frozen_account"))).ToArray());
    }
    public async Task<OperationResult> RenamePendingAsync(string oldOperationId, string newOperationId, CancellationToken cancellationToken = default)
    {
        var result = await database.ExecuteAsync(new(
            "UPDATE sync_outbox SET operation_id=$new WHERE operation_id=$old",
            new Dictionary<string, object?> { ["$old"] = oldOperationId, ["$new"] = newOperationId }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }
    public async Task<OperationResult> FreezePendingCommandAsync(string operationId, string commandJson, string account, CancellationToken cancellationToken = default)
    {
        var result = await database.ExecuteAsync(new("""
            UPDATE sync_outbox SET frozen_command_json=$command,frozen_account=$account
            WHERE operation_id=$id AND frozen_command_json IS NULL
            """, new Dictionary<string, object?> { ["$id"] = operationId, ["$command"] = commandJson, ["$account"] = account }), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult.Failure(result.Error!);
        return result.Value == 1 ? OperationResult.Success() : OperationResult.Failure(new(ErrorCodes.Conflict, "待上传操作已变更，请重新同步。"));
    }
    public async Task<OperationResult<TaskSyncRecord?>> GetItemAsync(string kind, string key, CancellationToken token = default)
    {
        if (kind != "task" || !key.StartsWith("task.", StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(key[5..], out var id))
            return OperationResult<TaskSyncRecord?>.Success(null);
        var rows = await database.QueryAsync(new($"SELECT {SyncStateColumns} FROM task_sync_state WHERE task_id=$id",
            new Dictionary<string, object?> { ["$id"] = id.ToString("D") }), token).ConfigureAwait(false);
        if (!rows.IsSuccess) return OperationResult<TaskSyncRecord?>.Failure(rows.Error!);
        if (rows.Value.Count == 0) return OperationResult<TaskSyncRecord?>.Success(null);
        var row = rows.Value[0];
        var attachments = await AttachmentsAsync(id, token).ConfigureAwait(false);
        return attachments.IsSuccess
            ? OperationResult<TaskSyncRecord?>.Success(ReadRecord(row, ParseTask(row.String("payload_json")), attachments.Value))
            : OperationResult<TaskSyncRecord?>.Failure(attachments.Error!);
    }

    private static TaskSyncRecord ReadRecord(SqlRow row, TaskItemDto task, IReadOnlyList<TaskSyncAttachment> attachments) =>
        new(task, row.Int64("deleted") == 1, row.Int64("server_revision"), row.NullableString("source_operation"), attachments,
            row.NullableString("base_proof_json"), row.NullableString("snapshot_id"));

    public async Task<OperationResult<long>> GetCursorAsync(CancellationToken cancellationToken = default)
    {
        var meta = await MetaAsync("cursor", cancellationToken).ConfigureAwait(false);
        return meta.IsSuccess ? OperationResult<long>.Success(long.TryParse(meta.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cursor) ? cursor : 0) : OperationResult<long>.Failure(meta.Error!);
    }
    public Task<OperationResult<string?>> GetEpochAsync(CancellationToken cancellationToken = default) => MetaAsync("epoch", cancellationToken);
    public async Task<OperationResult> MarkPushedAsync(string operationId, long serverRevision, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            var values = new Dictionary<string, object?> { ["$operation"] = operationId, ["$revision"] = serverRevision };
            // 上传成功的新附件在本地仍记 0；命令提交后服务端把它的 server_revision 设为任务主版本。
            // 这里同步本机基线，避免下一次编辑重发 base=0 变更，也保证删除时能带上正确基准。
            var command = session.Query(new("SELECT COALESCE(frozen_command_json,command_json) AS command_json FROM sync_outbox WHERE operation_id=$operation AND kind='task' LIMIT 1", values)).FirstOrDefault();
            var committedTombstones = new List<string>();
            if (command is not null)
            {
                try
                {
                    using var document = JsonDocument.Parse(command.String("command_json"));
                    if (document.RootElement.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
                        foreach (var attachment in attachments.EnumerateArray())
                            if (attachment.TryGetProperty("id", out var id) && Guid.TryParse(id.GetString(), out var attachmentId))
                                session.Execute(new("UPDATE task_attachments SET server_revision=$revision WHERE id=$id AND server_revision=0",
                                    new Dictionary<string, object?> { ["$revision"] = serverRevision, ["$id"] = attachmentId.ToString("D") }));
                    // 只清理本次冻结命令确实携带的删除变更：命令在途期间用户新增的删除意图
                    // 不在本次命令里，必须保留到下一轮发送，否则会丢删除而复活附件。
                    if (document.RootElement.TryGetProperty("attachments", out var changes) && changes.ValueKind == JsonValueKind.Array)
                        foreach (var change in changes.EnumerateArray())
                            if (change.ValueKind == JsonValueKind.Object
                                && change.TryGetProperty("id", out var changeId) && Guid.TryParse(changeId.GetString(), out var tombstoneId)
                                && change.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                                committedTombstones.Add(tombstoneId.ToString("D"));
                }
                catch (JsonException) { /* 冻结命令损坏时保持原基线，下一轮按墓碑/清单规则处理。 */ }
            }
            session.Execute(new("""
                UPDATE task_sync_state SET server_revision=$revision,source_operation=$operation,
                    base_proof_json=NULL,snapshot_id=NULL
                WHERE server_revision<=$revision AND task_id=(
                    SELECT substr(item_key,6) FROM sync_outbox WHERE operation_id=$operation AND kind='task')
                """, values));
            // 附件删除变更已随任务命令提交；只清理本次命令包含的墓碑行，其余保持到下一轮。
            foreach (var tombstoneId in committedTombstones)
                session.Execute(new("DELETE FROM task_attachments WHERE id=$id AND stored_path LIKE $tombstone",
                    new Dictionary<string, object?> { ["$id"] = tombstoneId, ["$tombstone"] = SqliteTaskAttachmentRepository.TombstonePrefix + "%" }));
            session.Execute(new("DELETE FROM sync_outbox WHERE operation_id=$operation", values));
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    /// <summary>
    /// 历史恢复/重建可能只留下 outbox 项而没有对应任务行；服务端也可能确定性拒绝一条本可重建的命令。
    /// 两种来源都转成终止冲突：sync_conflicts 保留可诊断的原始载荷与明确原因，sync_outbox 删除，
    /// 后续同步轮次不再为它反复失败。冲突记录保持可见直到用户处理。
    /// <para>
    /// 不再一律写 orphan=true：仅当本地任务投影确实不存在（item_key 对应的 task_sync_state 缺失）
    /// 才标记为孤儿；服务端拒绝类冲突写 orphan=false，并在 reason 中保留服务端错误码与消息。
    /// </para>
    /// </summary>
    public async Task<OperationResult> QuarantinePendingAsync(TaskSyncPending pending, string reason, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            // 孤儿判定：任务类 outbox 项在本地投影里已无对应行；非任务类无法用任务投影判断，按非孤儿记录。
            var orphan = pending.Kind == "task" && session.Query(new(
                "SELECT 1 FROM task_sync_state WHERE task_id=substr($key,6) LIMIT 1",
                new Dictionary<string, object?> { ["$key"] = pending.Key })).Count == 0;
            session.Execute(new("INSERT OR REPLACE INTO sync_conflicts(operation_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,created_at) VALUES($operation,$kind,$key,0,$authoritative,$local,$now)", new Dictionary<string, object?>
            {
                ["$operation"] = pending.OperationId,
                ["$kind"] = pending.Kind,
                ["$key"] = pending.Key,
                ["$authoritative"] = JsonSerializer.Serialize(new { orphan, reason, attempts = pending.Attempts, operationId = pending.OperationId }, SyncJson.Options),
                ["$local"] = pending.PayloadJson,
                ["$now"] = DateTimeOffset.UtcNow.ToString("O")
            }));
            session.Execute(new("DELETE FROM sync_outbox WHERE operation_id=$operation", new Dictionary<string, object?> { ["$operation"] = pending.OperationId }));
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }

    /// <summary>
    /// 持久化可重试失败命令的尝试次数：同一事务内只更新 sync_outbox.attempts，command_json 与其
    /// 冻结载荷保持不变，避免把已渲染的命令体重新洗掉。行不存在（该项已在成功推送后删除）按幂等
    /// 成功处理，返回成功而不是 NotFound——调用方无法据此判断竞态，重试记账不该因此阻断同步。
    /// </summary>
    public async Task<OperationResult> IncrementAttemptsAsync(string operationId, int attempts, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            session.Execute(new("UPDATE sync_outbox SET attempts=$attempts WHERE operation_id=$id",
                new Dictionary<string, object?> { ["$attempts"] = attempts, ["$id"] = operationId }));
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    public Task<OperationResult> ApplyChangesAsync(IReadOnlyList<TaskSyncRecord> records, long cursor, string epoch, string? snapshotId, CancellationToken cancellationToken = default) => ApplyCoreAsync(records, cursor, epoch, snapshotId, false, cancellationToken);
    public Task<OperationResult> ReplaceSnapshotAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default) => ApplyCoreAsync(records, cursor, epoch, null, true, cancellationToken);
    public Task<OperationResult<int>> ConflictsAsync(CancellationToken cancellationToken = default) => CountAsync("sync_conflicts", cancellationToken);
    public async Task<OperationResult> PrepareRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, CancellationToken cancellationToken = default)
    {
        foreach (var record in records) if (record.Task.Title is null || record.Task.Notes is null || record.ServerRevision < 0) return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复快照无效。"));
        var result = await database.TransactionAsync(session =>
        {
            session.Execute(new("DELETE FROM sync_restore_stage"));
            foreach (var record in records)
            {
                session.Execute(new("INSERT INTO sync_restore_stage(kind,item_key,payload_json,server_revision,deleted,attachments_json) VALUES('task',$key,$payload,$revision,$deleted,$attachments)", new Dictionary<string, object?> { ["$key"] = "task." + record.Task.Id, ["$payload"] = JsonSerializer.Serialize(SyncTaskFlatten.Flat(record.Task, record.Attachments), SyncJson.Options), ["$revision"] = record.ServerRevision, ["$deleted"] = record.Deleted ? 1L : 0L, ["$attachments"] = JsonSerializer.Serialize(record.Attachments, SyncJson.Options) }));
            }
            session.Execute(new("INSERT INTO sync_restore_meta(key,value) VALUES('epoch',$epoch) ON CONFLICT(key) DO UPDATE SET value=excluded.value", new Dictionary<string, object?> { ["$epoch"] = epoch }));
            session.Execute(new("INSERT INTO sync_restore_meta(key,value) VALUES('cursor',$cursor) ON CONFLICT(key) DO UPDATE SET value=excluded.value", new Dictionary<string, object?> { ["$cursor"] = cursor.ToString(CultureInfo.InvariantCulture) }));
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    public async Task<OperationResult> CommitRestoreAsync(IReadOnlyList<TaskSyncRecord> records, string epoch, long cursor, Mosaic.Settings.Contracts.SettingsRestoreOperation? settings, Mosaic.Settings.Contracts.ISettingsRestoreTransaction? settingsRestore, CancellationToken cancellationToken = default)
    {
        var staged = await database.QueryAsync(new("SELECT kind,item_key,payload_json,server_revision,deleted,attachments_json FROM sync_restore_stage"), cancellationToken).ConfigureAwait(false);
        if (!staged.IsSuccess) return OperationResult.Failure(staged.Error!);
        if (staged.Value.Count != records.Count) return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复暂存与快照不一致。"));
        // 暂存阶段写入的附件集合必须与提交清单逐键一致：快照 item 的附件是权威输入，
        // 不一致时整次恢复拒绝，不能只按任务行覆盖而丢掉或混入附件。
        var stagedAttachments = staged.Value.ToDictionary(row => row.String("item_key"), row => row.String("attachments_json"), StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (!stagedAttachments.TryGetValue("task." + record.Task.Id, out var attachmentsJson) || !SameAttachmentIds(attachmentsJson, record.Attachments.Where(attachment => !attachment.Deleted).ToArray()))
                return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复附件集合与暂存不一致。"));
        }
        // epoch 与 cursor 是服务端快照的同一对坐标：提交时必须与暂存值一致，避免恢复后游标回退或跳变。
        var stagedMeta = await database.QueryAsync(new("SELECT key,value FROM sync_restore_meta"), cancellationToken).ConfigureAwait(false);
        if (!stagedMeta.IsSuccess) return OperationResult.Failure(stagedMeta.Error!);
        var stagedValues = stagedMeta.Value.ToDictionary(row => row.String("key"), row => row.String("value"), StringComparer.Ordinal);
        if (!stagedValues.TryGetValue("epoch", out var stagedEpoch) || stagedEpoch != epoch)
            return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复 epoch 与暂存不一致。"));
        if (!stagedValues.TryGetValue("cursor", out var stagedCursorText) || !long.TryParse(stagedCursorText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stagedCursor) || stagedCursor != cursor)
            return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复 cursor 与暂存不一致。"));
        var result = await database.TransactionAsync(session =>
        {
            foreach (var record in records)
            {
                var count = session.Execute(new("DELETE FROM sync_restore_stage WHERE kind='task' AND item_key=$key AND server_revision=$revision AND deleted=$deleted", new Dictionary<string, object?> { ["$key"] = "task." + record.Task.Id, ["$revision"] = record.ServerRevision, ["$deleted"] = record.Deleted ? 1L : 0L }));
                if (count != 1) return OperationResult.Failure(new(ErrorCodes.ValidationFailed, "恢复校验失败，旧数据未修改。"));
            }
            // 恢复只替换任务投影；sync_outbox 是用户尚未送达服务端的操作，必须保留。
            // 有未确认 outbox 项的任务行与附件也一并保留：若删掉行只留队列项，上传阶段将找不到
            // 本地任务而无法重建命令（历史缺陷）。快照中的同 id 记录随后照常覆盖这些行。
            var plannedDates = CapturePlannedDates(session);
            ClearProjectionKeepingPending(session);
            session.Execute(new("DELETE FROM sync_conflicts"));
            foreach (var record in records)
            {
                // 快照含墓碑时与 ApplyCoreAsync 的快照重建语义一致：本地仍有待发 outbox 的任务
                // 保留任务/附件投影与队列项，留待后续上传；无 pending 的墓碑照常删除。
                if (record.Deleted && PendingForTask(session, record.Task.Id.ToString()).Count > 0) continue;
                WriteRecord(session, record);
            }
            RestorePlannedDates(session, plannedDates);
            if (settings is not null && settingsRestore is not null)
            {
                var committed = settingsRestore.Commit(session, settings, cancellationToken);
                if (!committed.IsSuccess) return OperationResult.Failure(committed.Error!);
            }
            session.Execute(new("DELETE FROM sync_restore_stage")); session.Execute(new("DELETE FROM sync_restore_meta"));
            SetMeta(session, "epoch", epoch);
            SetMeta(session, "cursor", cursor.ToString(CultureInfo.InvariantCulture));
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }

    public async Task<OperationResult> ApplyCurrentTaskAsync(TaskSyncRecord record, string epoch, CancellationToken cancellationToken = default, bool respectPendingOutbox = false)
    {
        // 附件 409 恢复用。默认（respectPendingOutbox=false）以服务端当前附件为准强制重投影该任务，
        // 绕过“存在 outbox 项即跳过或转冲突”的增量路径——这是附件 409 恢复明确需要的，服务端已删的附件行
        // 会被清除、已变的附件基线随 upsert 前进、本地未上传（server_revision=0）的新附件必须保留。
        // respectPendingOutbox=true 必须遵守既有 outbox 跳过/冲突语义：该任务仍有待发编辑时
        // 不得覆盖本地投影，服务端更新更高时只记一条冲突交由既有冲突入口暴露，避免覆盖尚未送达的本地编辑。
        // 不回退：服务端主版本低于本地时直接成功返回，旧数据不动。
        var result = await database.TransactionAsync(session =>
        {
            if (GetMeta(session, "epoch") is { } previousEpoch && previousEpoch != epoch)
                return OperationResult.Failure(new(ErrorCodes.Conflict, "同步基线发生变化，请先完整同步。"));
            var id = record.Task.Id.ToString();
            var local = session.Query(new("SELECT server_revision,payload_json FROM task_sync_state WHERE task_id=$id", new Dictionary<string, object?> { ["$id"] = id }));
            if (local.Count > 0 && record.ServerRevision < local[0].Int64("server_revision"))
                return OperationResult.Success();
            if (respectPendingOutbox)
            {
                var pending = session.Query(new("SELECT operation_id FROM sync_outbox WHERE item_key=$key ORDER BY sequence LIMIT 1", new Dictionary<string, object?> { ["$key"] = "task." + id }));
                var localRevision = local.Count > 0 ? local[0].Int64("server_revision") : 0;
                if (pending.Count > 0 && record.ServerRevision >= localRevision)
                {
                    // 无更新：保留本地投影，不写盘也不记冲突。
                    if (record.ServerRevision == localRevision)
                    {
                        SetMeta(session, "epoch", epoch);
                        return OperationResult.Success();
                    }
                    // 服务端已有更高版本与本地待发编辑冲突：写入冲突行、保留本地投影，等待用户处理。
                    session.Execute(new("INSERT OR IGNORE INTO sync_conflicts(operation_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,created_at) VALUES($operation,'task',$key,$base,$authoritative,$local,$now)", new Dictionary<string, object?>
                    {
                        ["$operation"] = pending[0].String("operation_id"), ["$key"] = "task." + id, ["$base"] = record.ServerRevision,
                        ["$authoritative"] = JsonSerializer.Serialize(SyncTaskFlatten.Flat(record.Task, record.Attachments), SyncJson.Options),
                        ["$local"] = local.Count > 0 ? local[0].NullableString("payload_json") : null,
                        ["$now"] = DateTimeOffset.UtcNow.ToString("O"),
                    }));
                    SetMeta(session, "epoch", epoch);
                    return OperationResult.Success();
                }
            }
            WriteRecord(session, record, newer: false, protectPending: false);
            SetMeta(session, "epoch", epoch);
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }

    private async Task<OperationResult> ApplyCoreAsync(IReadOnlyList<TaskSyncRecord> records, long? cursor, string epoch, string? snapshotId, bool replace, CancellationToken token)
    {
        var result = await database.TransactionAsync(session =>
        {
            var current = GetMeta(session, "cursor");
            var existingCursor = long.TryParse(current, out var value) ? value : 0;
            if (!replace && cursor < existingCursor) return OperationResult.Failure(new(ErrorCodes.Conflict, "忽略倒退的同步响应。"));
            if (cursor is null && GetMeta(session, "epoch") is { } previousEpoch && previousEpoch != epoch)
                return OperationResult.Failure(new(ErrorCodes.Conflict, "同步基线发生变化，请先完整同步。"));
            var plannedDates = replace ? CapturePlannedDates(session) : null;
            if (replace)
            {
                // 快照重建只替换任务投影与游标；sync_outbox 中的未送达操作必须保留，
                // 其任务行与附件投影同样保留，快照内同 id 记录随后照常覆盖。
                ClearProjectionKeepingPending(session);
            }
            foreach (var record in records)
            {
                var id = record.Task.Id.ToString();
                // 查询必须一并读取 deleted：只选 server_revision/payload_json 时，下方墓碑分支读取
                // local[0].Int64("deleted") 会抛 KeyNotFoundException，DatabaseWorker 转
                // STORAGE_UNAVAILABLE 并回滚整页变更，手机端完成/删除永远无法落地。
                var local = session.Query(new("SELECT server_revision,deleted,payload_json FROM task_sync_state WHERE task_id=$id", new Dictionary<string, object?> { ["$id"] = id }));
                var newer = true;
                if (local.Count > 0)
                {
                    var localRevision = local[0].Int64("server_revision");
                    if (record.ServerRevision < localRevision) continue;
                    newer = record.ServerRevision > localRevision;
                    if (record.Deleted)
                    {
                        // 快照/备份重建：仍有待发 outbox 的任务投影保留（无 pending 的行已被
                        // ClearProjectionKeepingPending 清除，local.Count 为 0 时照常写墓碑）。
                        if (replace) continue;
                        var pending = PendingForTask(session, id);
                        if (pending.Count > 0)
                        {
                            // 本地有待发编辑：墓碑走既有冲突流程，写 sync_conflicts、保留本地投影，不静默丢弃。
                            session.Execute(new("INSERT OR IGNORE INTO sync_conflicts(operation_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,created_at) VALUES($operation,'task',$key,$base,$authoritative,$local,$now)", new Dictionary<string, object?> { ["$operation"] = pending[0].String("operation_id"), ["$key"] = "task." + id, ["$base"] = record.ServerRevision, ["$authoritative"] = JsonSerializer.Serialize(SyncTaskFlatten.Flat(record.Task, record.Attachments), SyncJson.Options), ["$local"] = local[0].NullableString("payload_json"), ["$now"] = DateTimeOffset.UtcNow.ToString("O") }));
                            continue;
                        }
                        // 本地已是同版本墓碑：幂等，无需重复写投影。
                        if (local[0].Int64("deleted") == 1 && record.ServerRevision == localRevision) continue;
                        WriteRecord(session, record with { SnapshotId = snapshotId, BaseProofJson = snapshotId is null ? null : JsonSerializer.Serialize(new { snapshotId, itemServerRevision = record.ServerRevision }) }, newer, authoritativeAttachments: replace || record.AttachmentsAuthoritative);
                        continue;
                    }
                    var pendingEdit = PendingForTask(session, id);
                    if (!replace && pendingEdit.Count > 0 && record.ServerRevision >= localRevision)
                    {
                        if (record.ServerRevision == localRevision) continue;
                        session.Execute(new("INSERT OR IGNORE INTO sync_conflicts(operation_id,kind,item_key,base_server_revision,authoritative_json,local_payload_json,created_at) VALUES($operation,'task',$key,$base,$authoritative,$local,$now)", new Dictionary<string, object?> { ["$operation"] = pendingEdit[0].String("operation_id"), ["$key"] = "task." + id, ["$base"] = record.ServerRevision, ["$authoritative"] = JsonSerializer.Serialize(SyncTaskFlatten.Flat(record.Task, record.Attachments), SyncJson.Options), ["$local"] = local[0].NullableString("payload_json"), ["$now"] = DateTimeOffset.UtcNow.ToString("O") }));
                        continue;
                    }
                }
                WriteRecord(session, record with { SnapshotId = snapshotId, BaseProofJson = snapshotId is null ? null : JsonSerializer.Serialize(new { snapshotId, itemServerRevision = record.ServerRevision }) }, newer, authoritativeAttachments: replace || record.AttachmentsAuthoritative);
            }
            if (plannedDates is not null) RestorePlannedDates(session, plannedDates);
            SetMeta(session, "epoch", epoch);
            if (cursor is { } next) SetMeta(session, "cursor", next.ToString(CultureInfo.InvariantCulture));
            return OperationResult.Success();
        }, token).ConfigureAwait(false);
        return result.Map();
    }

    private static void WriteRecord(ITransactionSession session, TaskSyncRecord record, bool newer = true, bool protectPending = true, bool authoritativeAttachments = true)
    {
        var id = record.Task.Id.ToString();
        if (record.Deleted)
        {
            session.Execute(new("DELETE FROM task_attachments WHERE task_id=$id", new Dictionary<string, object?> { ["$id"] = id }));
            session.Execute(new("DELETE FROM tasks WHERE id=$id", new Dictionary<string, object?> { ["$id"] = id }));
        }
        else
        {
            var values = SqliteTaskRepository.Values(record.Task);
            values["$newer"] = newer;
            // 计划日期是桌面端本地字段：同步 payload 没有它，写入时既不携带也不覆盖，
            // 避免服务端记录把用户本地编排的日期抹成 NULL。
            values.Remove("$plannedDate");
            session.Execute(new("""
                INSERT INTO tasks(id,title,notes,completed,created_at,updated_at,revision,completed_at,archived_at,restored_at)
                VALUES($id,$title,$notes,$completed,$created,$updated,$revision,$completedAt,$archivedAt,$restoredAt)
                ON CONFLICT(id) DO UPDATE SET title=excluded.title,notes=excluded.notes,completed=excluded.completed,
                    created_at=excluded.created_at,updated_at=excluded.updated_at,
                    revision=CASE WHEN $newer THEN MAX(tasks.revision+1,excluded.revision) ELSE tasks.revision END,
                    completed_at=excluded.completed_at,archived_at=excluded.archived_at,restored_at=excluded.restored_at
                """, values));
        }
        ProjectAttachments(session, record, protectPending, authoritativeAttachments);
        // task_sync_state.task_version 列保留（迁移 007），但 N21 起不再写入，仅留既有值只读。
        session.Execute(new("""
            INSERT INTO task_sync_state(task_id,server_revision,deleted,tombstone_revision,source_operation,payload_json,updated_at,base_proof_json,snapshot_id)
            VALUES($id,$revision,$deleted,$tombstone,$source,$payload,$now,$baseProof,$snapshot)
            ON CONFLICT(task_id) DO UPDATE SET server_revision=excluded.server_revision,deleted=excluded.deleted,
                tombstone_revision=MAX(task_sync_state.tombstone_revision,excluded.tombstone_revision),
                source_operation=excluded.source_operation,payload_json=excluded.payload_json,updated_at=excluded.updated_at,
                base_proof_json=excluded.base_proof_json,snapshot_id=excluded.snapshot_id
            """, new Dictionary<string, object?>
            {
                ["$id"] = id, ["$revision"] = record.ServerRevision, ["$deleted"] = record.Deleted,
                ["$tombstone"] = record.Deleted ? record.ServerRevision : 0L, ["$source"] = record.SourceOperation,
                ["$payload"] = JsonSerializer.Serialize(SyncTaskFlatten.Flat(record.Task, record.Attachments), SyncJson.Options),
                ["$now"] = DateTimeOffset.UtcNow.ToString("O"), ["$baseProof"] = record.BaseProofJson,
                ["$snapshot"] = record.SnapshotId,
            }));
    }

    /// <summary>
    /// 快照/增量里的附件元数据投影到 task_attachments，任务详情才能列出对端附件。
    /// 只写元数据（stored_path 留空），字节由同步下载阶段导入；已存在的本地行保留路径，
    /// 避免权威回执覆盖掉本机已落盘文件的定位。
    /// 删除只针对“服务端已知且不在本次清单”的附件：server_revision=0 的本地新附件
    /// （outbox 仍引用其字节）必须保留；protectPending 时，仍被待发 outbox 载荷引用的
    /// 服务端附件也保留，避免快照恢复误删尚未送达的上传意图。
    /// </summary>
    private static void ProjectAttachments(ITransactionSession session, TaskSyncRecord record, bool protectPending = true, bool authoritative = true)
    {
        var taskId = record.Task.Id.ToString("D");
        if (record.Deleted) return;
        // record.Attachments 只有在权威输入下才是完整清单：任务载荷自带 attachments 数组
        // （增量页的主要形态，Android 同样按它投影）、快照 attachments_json、服务端当前项。
        // 非权威输入（历史/迁移载荷缺该属性、载荷元素畸形）不得据此删除本地行。
        if (!authoritative) return;
        var active = record.Attachments.Where(attachment => !attachment.Deleted).ToArray();
        var keep = new Dictionary<string, object?> { ["$task"] = taskId, ["$tombstone"] = SqliteTaskAttachmentRepository.TombstonePrefix + "%" };
        var excluded = new List<string>();
        if (protectPending)
        {
            var pending = PendingOutboxAttachmentIds(session, taskId);
            var index = 0;
            foreach (var attachmentId in pending)
            {
                keep["$hold" + index] = attachmentId;
                excluded.Add("$hold" + index);
                index++;
            }
        }
        var notHeld = excluded.Count == 0 ? "" : $" AND id NOT IN ({string.Join(',', excluded)})";
        if (active.Length == 0)
        {
            session.Execute(new($"DELETE FROM task_attachments WHERE task_id=$task AND server_revision>0 AND stored_path NOT LIKE $tombstone{notHeld}",
                keep));
            return;
        }
        var placeholders = new List<string>(active.Length);
        for (var index = 0; index < active.Length; index++)
        {
            keep["$keep" + index] = active[index].Id;
            placeholders.Add("$keep" + index);
        }
        session.Execute(new($"DELETE FROM task_attachments WHERE task_id=$task AND server_revision>0 AND id NOT IN ({string.Join(',', placeholders)}) AND stored_path NOT LIKE $tombstone{notHeld}", keep));
        foreach (var attachment in active)
        {
            session.Execute(new("""
                INSERT INTO task_attachments(id,task_id,file_name,stored_path,size_bytes,added_at,server_revision)
                VALUES($id,$task,$name,'',$size,$added,$revision)
                ON CONFLICT(id) DO UPDATE SET task_id=excluded.task_id,file_name=excluded.file_name,
                    size_bytes=excluded.size_bytes,added_at=excluded.added_at,
                    server_revision=CASE WHEN task_attachments.server_revision > 0
                        THEN task_attachments.server_revision ELSE excluded.server_revision END
                """, new Dictionary<string, object?>
            {
                ["$id"] = attachment.Id, ["$task"] = taskId, ["$name"] = attachment.FileName,
                ["$size"] = attachment.SizeBytes,
                ["$added"] = attachment.AddedAtUtc == DateTimeOffset.MinValue ? DateTimeOffset.UnixEpoch.ToString("O", CultureInfo.InvariantCulture) : attachment.AddedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                ["$revision"] = attachment.ServerRevision,
            }));
        }
    }

    /// <summary>待发任务命令载荷里引用的附件 id：快照恢复不得删除这些服务端附件的本地投影。</summary>
    private static HashSet<string> PendingOutboxAttachmentIds(ITransactionSession session, string taskId)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = session.Query(new("SELECT COALESCE(frozen_command_json,command_json) AS command_json FROM sync_outbox WHERE kind='task' AND item_key=$key",
            new Dictionary<string, object?> { ["$key"] = "task." + taskId }));
        foreach (var row in rows)
        {
            var json = row.NullableString("command_json");
            if (string.IsNullOrEmpty(json)) continue;
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                // command_json 有两种形态：待发命令是扁平任务载荷（attachments 在根），冻结命令是
                // SyncCommand（attachments 嵌在 payload 下）。两种都必须解析，否则非冻结的待发编辑
                // 引用的 rev>0 服务端附件会在快照恢复时被误删。
                var scope = document.RootElement;
                if (document.RootElement.TryGetProperty("payload", out var nested) && nested.ValueKind == JsonValueKind.Object)
                    scope = nested;
                if (scope.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array)
                    foreach (var attachment in attachments.EnumerateArray())
                        if (attachment.ValueKind == JsonValueKind.Object && attachment.TryGetProperty("id", out var id)
                            && Guid.TryParse(id.GetString(), out var parsed))
                            ids.Add(parsed.ToString("D"));
            }
            catch (JsonException) { /* 损坏的冻结命令交给后续上传阶段处理，这里不阻断恢复。 */ }
        }
        return ids;
    }

    /// <summary>
    /// 清除任务投影，但保留仍有未确认 outbox 项的任务行及其附件。本地待发意图（新建/修改/删除）
    /// 必须能在恢复后继续上传；只清投影会把队列项变成孤儿，令整轮同步永久失败。
    /// </summary>
    private static void ClearProjectionKeepingPending(ITransactionSession session)
    {
        session.Execute(new("DELETE FROM task_attachments WHERE task_id NOT IN (SELECT substr(item_key,6) FROM sync_outbox WHERE kind='task')"));
        session.Execute(new("DELETE FROM tasks WHERE id NOT IN (SELECT substr(item_key,6) FROM sync_outbox WHERE kind='task')"));
        session.Execute(new("DELETE FROM task_sync_state WHERE task_id NOT IN (SELECT substr(item_key,6) FROM sync_outbox WHERE kind='task')"));
    }
    /// <summary>
    /// 快照/恢复重建投影前记下本地计划日期。服务端快照不含日期字段，重建后按任务 id 回填，
    /// 保证同步不会把用户本地日历编排的日期清掉。
    /// </summary>
    private static Dictionary<string, string> CapturePlannedDates(ITransactionSession session) =>
        session.Query(new("SELECT id,planned_date_utc FROM tasks WHERE planned_date_utc IS NOT NULL"))
            .ToDictionary(row => row.String("id"), row => row.String("planned_date_utc"), StringComparer.Ordinal);
    private static void RestorePlannedDates(ITransactionSession session, Dictionary<string, string> dates)
    {
        foreach (var (id, date) in dates)
            session.Execute(new("UPDATE tasks SET planned_date_utc=$date WHERE id=$id AND planned_date_utc IS NULL", new Dictionary<string, object?> { ["$id"] = id, ["$date"] = date }));
    }
    /// <summary>该任务最早的待发 outbox 项；增量同步与快照/恢复的墓碑分支共用同一判定。</summary>
    private static IReadOnlyList<SqlRow> PendingForTask(ITransactionSession session, string id) =>
        session.Query(new("SELECT operation_id FROM sync_outbox WHERE item_key=$key ORDER BY sequence LIMIT 1", new Dictionary<string, object?> { ["$key"] = "task." + id }));
    private async Task<OperationResult<IReadOnlyList<TaskSyncAttachment>>> AttachmentsAsync(Guid id, CancellationToken token)
    {
        var table = await database.QueryAsync(new("SELECT name FROM sqlite_master WHERE type='table' AND name='task_attachments'"), token).ConfigureAwait(false);
        if (table.IsSuccess && table.Value.Count == 0) return OperationResult<IReadOnlyList<TaskSyncAttachment>>.Success([]);
        var result = await database.QueryAsync(new("SELECT id,file_name,stored_path,size_bytes,added_at,server_revision FROM task_attachments WHERE task_id=$id ORDER BY added_at,id", new Dictionary<string, object?> { ["$id"] = id.ToString() }), token).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult<IReadOnlyList<TaskSyncAttachment>>.Success(result.Value.Select(r =>
        {
            var storedPath = r.String("stored_path");
            var deleted = SqliteTaskAttachmentRepository.IsTombstone(storedPath);
            return new TaskSyncAttachment(r.String("id"), r.String("file_name"), deleted ? "" : storedPath, r.Int64("size_bytes"),
                DateTimeOffset.Parse(r.String("added_at"), CultureInfo.InvariantCulture), null, deleted, r.Int64("server_revision"));
        }).ToArray()) : OperationResult<IReadOnlyList<TaskSyncAttachment>>.Failure(result.Error!);
    }
    private static TaskItemDto ParseTask(string json)
    {
        using var document = JsonDocument.Parse(json); var p = document.RootElement;
        DateTimeOffset? Date(string key) => p.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? DateTimeOffset.Parse(value.GetString()!, CultureInfo.InvariantCulture) : null;
        return new(Guid.Parse(p.GetProperty("id").GetString()!), p.GetProperty("title").GetString()!, p.GetProperty("notes").GetString()!, p.GetProperty("isCompleted").GetBoolean(), DateTimeOffset.Parse(p.GetProperty("createdAtUtc").GetString()!, CultureInfo.InvariantCulture), DateTimeOffset.Parse(p.GetProperty("updatedAtUtc").GetString()!, CultureInfo.InvariantCulture), p.GetProperty("revision").GetInt64()) { CompletedAtUtc = Date("completedAtUtc"), ArchivedAtUtc = Date("archivedAtUtc"), RestoredAtUtc = Date("restoredAtUtc") };
    }
    private async Task<OperationResult<string?>> MetaAsync(string key, CancellationToken token)
    {
        var result = await database.QueryAsync(new("SELECT value FROM sync_meta WHERE key=$key", new Dictionary<string, object?> { ["$key"] = key }), token).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult<string?>.Success(result.Value.Count == 0 ? null : result.Value[0].String("value")) : OperationResult<string?>.Failure(result.Error!);
    }
    private async Task<OperationResult<int>> CountAsync(string table, CancellationToken token)
    {
        var result = await database.QueryAsync(new("SELECT COUNT(*) AS count FROM " + table), token).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult<int>.Success((int)result.Value[0].Int64("count")) : OperationResult<int>.Failure(result.Error!);
    }
    private static string? GetMeta(ITransactionSession session, string key) { var rows = session.Query(new("SELECT value FROM sync_meta WHERE key=$key", new Dictionary<string, object?> { ["$key"] = key })); return rows.Count == 0 ? null : rows[0].String("value"); }
    /// <summary>暂存附件与提交清单按 id 顺序逐项比对；形状不可解析即视为不一致。</summary>
    private static bool SameAttachmentIds(string stagedJson, IReadOnlyList<TaskSyncAttachment> attachments)
    {
        try
        {
            using var document = JsonDocument.Parse(stagedJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var ids = document.RootElement.EnumerateArray().Select(element =>
                element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString() : null).ToArray();
            if (ids.Length != attachments.Count || ids.Any(id => id is null)) return false;
            return ids.Select((id, index) => string.Equals(id, attachments[index].Id, StringComparison.Ordinal)).All(same => same);
        }
        catch (JsonException) { return false; }
    }

    private static void SetMeta(ITransactionSession session, string key, string value) => session.Execute(new("INSERT INTO sync_meta(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value", new Dictionary<string, object?> { ["$key"] = key, ["$value"] = value }));
}
