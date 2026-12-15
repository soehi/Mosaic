using System.Globalization;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Tasks.Sqlite.Internal;

internal sealed class SqliteTaskRepository(IDatabaseSession database) : ITaskRepository
{
    public async Task<OperationResult> InsertAsync(TaskItemDto task, CancellationToken cancellationToken = default) =>
        (await database.TransactionAsync(session =>
        {
            session.Execute(new("INSERT INTO tasks(id,title,notes,completed,created_at,updated_at,revision,completed_at,archived_at,restored_at,planned_date_utc) VALUES($id,$title,$notes,$completed,$created,$updated,$revision,$completedAt,$archivedAt,$restoredAt,$plannedDate)", Values(task)));
            SyncMutation.Record(session, task, false);
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false)).Map();
    public async Task<OperationResult> UpdateAsync(TaskItemDto task, long expectedRevision, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            var values = Values(task); values.Add("$expected", expectedRevision);
            var count = session.Execute(new("UPDATE tasks SET title=$title,notes=$notes,completed=$completed,updated_at=$updated,revision=$revision,completed_at=$completedAt,archived_at=$archivedAt,restored_at=$restoredAt,planned_date_utc=$plannedDate WHERE id=$id AND revision=$expected", values));
            if (count != 1) return OperationResult.Failure(new(ErrorCodes.Conflict, "任务已更改或删除，请重新加载。"));
            SyncMutation.Record(session, task, false);
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    public async Task<OperationResult> DeleteAsync(Guid id, long expectedRevision, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            var rows = session.Query(new("SELECT * FROM tasks WHERE id=$id", new Dictionary<string, object?> { ["$id"] = id.ToString("D") }));
            // Match the repository contract (and MemoryTaskRepository): a delete against a row that
            // is gone is a stale-revision conflict, not a not-found, so retried deletes stay stable.
            if (rows.Count == 0) return OperationResult.Failure(new(ErrorCodes.Conflict, "任务已更改或删除，请重新加载。"));
            var task = Map(rows[0]);
            var count = session.Execute(new("DELETE FROM tasks WHERE id=$id AND revision=$expected", new Dictionary<string, object?> { ["$id"] = id.ToString("D"), ["$expected"] = expectedRevision }));
            if (count != 1) return OperationResult.Failure(new(ErrorCodes.Conflict, "任务已更改或删除，请重新加载。"));
            SyncMutation.Record(session, task with { Revision = expectedRevision + 1 }, true);
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    public async Task<OperationResult<TaskItemDto?>> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var rows = await database.QueryAsync(new("SELECT * FROM tasks WHERE id=$id", new Dictionary<string, object?> { ["$id"] = id.ToString("D") }), cancellationToken).ConfigureAwait(false);
        return rows.IsSuccess ? OperationResult<TaskItemDto?>.Success(rows.Value.Count == 0 ? null : Map(rows.Value[0])) : OperationResult<TaskItemDto?>.Failure(rows.Error!);
    }
    public async Task<OperationResult<IReadOnlyList<TaskItemDto>>> QueryAsync(TaskQuery query, CancellationToken cancellationToken = default)
    {
        var orderBy = query.SortOrder switch { TaskSortOrder.CreatedAsc => "created_at ASC", TaskSortOrder.TitleAsc => "title COLLATE NOCASE ASC", TaskSortOrder.TitleDesc => "title COLLATE NOCASE DESC", _ => "created_at DESC" };
        var where = Where(query, out var values);
        var columns = query.IncludeNotes ? "*" : "id,title,completed,created_at,updated_at,revision,completed_at,archived_at,restored_at,planned_date_utc";
        var paging = "";
        if (query.Limit > 0) { paging = " LIMIT $limit OFFSET $offset"; values["$limit"] = query.Limit; values["$offset"] = Math.Max(0, query.Offset); }
        var rows = await database.QueryAsync(new($"SELECT {columns} FROM tasks WHERE {where} ORDER BY {orderBy}, id COLLATE BINARY ASC{paging}", values), cancellationToken).ConfigureAwait(false);
        return rows.IsSuccess ? OperationResult<IReadOnlyList<TaskItemDto>>.Success(Array.AsReadOnly(rows.Value.Select(row => Map(row, query.IncludeNotes)).ToArray())) : OperationResult<IReadOnlyList<TaskItemDto>>.Failure(rows.Error!);
    }
    public async Task<OperationResult<TaskCountsDto>> QueryCountsAsync(TaskQuery query, CancellationToken cancellationToken = default)
    {
        var where = Where(query, out var values);
        var rows = await database.QueryAsync(new($"SELECT COUNT(*) AS total, COALESCE(SUM(CASE WHEN completed = 0 THEN 1 ELSE 0 END), 0) AS open FROM tasks WHERE {where}", values), cancellationToken).ConfigureAwait(false);
        return rows.IsSuccess ? OperationResult<TaskCountsDto>.Success(new((int)rows.Value[0].Int64("total"), (int)rows.Value[0].Int64("open"))) : OperationResult<TaskCountsDto>.Failure(rows.Error!);
    }
    private static string Where(TaskQuery query, out Dictionary<string, object?> values)
    {
        var scope = query.ArchiveScope switch { TaskArchiveScope.Active => " AND archived_at IS NULL", TaskArchiveScope.Archived => " AND archived_at IS NOT NULL", _ => "" };
        values = new Dictionary<string, object?> { ["$filter"] = (int)query.Filter, ["$completed"] = query.Filter == TaskFilter.Completed ? 1 : 0 };
        return $"($filter=0 OR completed=$completed){scope}";
    }
    public async Task<OperationResult<IReadOnlyList<TaskItemDto>>> QueryArchiveCandidatesAsync(DateTimeOffset cutoffUtc, int limit, CancellationToken cancellationToken = default)
    {
        var rows = await database.QueryAsync(new("SELECT * FROM tasks WHERE archived_at IS NULL AND completed = 1 AND completed_at IS NOT NULL AND MAX(completed_at, COALESCE(restored_at, completed_at)) <= $cutoff ORDER BY MAX(completed_at, COALESCE(restored_at, completed_at)), id LIMIT $limit", new Dictionary<string, object?> { ["$cutoff"] = Utc(cutoffUtc), ["$limit"] = limit }), cancellationToken).ConfigureAwait(false);
        return rows.IsSuccess ? OperationResult<IReadOnlyList<TaskItemDto>>.Success(Array.AsReadOnly(rows.Value.Select(row => Map(row)).ToArray())) : OperationResult<IReadOnlyList<TaskItemDto>>.Failure(rows.Error!);
    }
    public async Task<OperationResult> ReplaceAsync(TaskItemDto task, long expectedRevision, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            var values = Values(task); values.Add("$expected", expectedRevision);
            var count = session.Execute(new("UPDATE tasks SET title=$title,notes=$notes,completed=$completed,updated_at=$updated,revision=$revision,completed_at=$completedAt,archived_at=$archivedAt,restored_at=$restoredAt,planned_date_utc=$plannedDate WHERE id=$id AND revision=$expected", values));
            if (count != 1) return OperationResult.Failure(new(ErrorCodes.Conflict, "任务已更改或删除，请重新加载。"));
            SyncMutation.Record(session, task, false);
            return OperationResult.Success();
        }, cancellationToken).ConfigureAwait(false);
        return result.Map();
    }
    public async Task<OperationResult<TaskCreateOnceResult>> InsertOnceAsync(string sourceId, string requestKey, string payloadFingerprint, TaskItemDto task, CancellationToken cancellationToken = default)
    {
        var result = await database.TransactionAsync(session =>
        {
            var receipts = session.Query(new("SELECT r.task_id,r.payload_fingerprint,CASE WHEN t.id IS NULL THEN 0 ELSE 1 END AS task_exists FROM task_creation_receipts r LEFT JOIN tasks t ON t.id=r.task_id WHERE r.source_id=$source AND r.request_key=$key", new Dictionary<string, object?> { ["$source"] = sourceId, ["$key"] = requestKey }));
            if (receipts.Count > 0)
                return receipts[0].String("payload_fingerprint") == payloadFingerprint ? OperationResult<TaskCreateOnceResult>.Success(new(Guid.ParseExact(receipts[0].String("task_id"), "D"), TaskCreateOnceDisposition.AlreadyCreated, receipts[0].Int64("task_exists") == 1)) : OperationResult<TaskCreateOnceResult>.Failure(new(ErrorCodes.Conflict, "此创建请求标识已用于不同的任务内容。", "RequestKey"));
            session.Execute(new("INSERT INTO tasks(id,title,notes,completed,created_at,updated_at,revision,completed_at,archived_at,restored_at,planned_date_utc) VALUES($id,$title,$notes,$completed,$created,$updated,$revision,$completedAt,$archivedAt,$restoredAt,$plannedDate)", Values(task)));
            session.Execute(new("INSERT INTO task_creation_receipts(source_id,request_key,task_id,payload_fingerprint,created_at) VALUES($source,$key,$id,$fingerprint,$created)", new Dictionary<string, object?> { ["$source"] = sourceId, ["$key"] = requestKey, ["$id"] = task.Id.ToString("D"), ["$fingerprint"] = payloadFingerprint, ["$created"] = Utc(task.CreatedAtUtc)! }));
            SyncMutation.Record(session, task, false);
            return OperationResult<TaskCreateOnceResult>.Success(new(task.Id, TaskCreateOnceDisposition.Created, true));
        }, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? result.Value : OperationResult<TaskCreateOnceResult>.Failure(result.Error!);
    }
    public async Task<OperationResult<IReadOnlyList<TaskCreationReceiptDto>>> QueryCreationReceiptsAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new("SELECT r.source_id,r.request_key,r.task_id,r.payload_fingerprint,r.created_at,CASE WHEN t.id IS NULL THEN 0 ELSE 1 END AS task_exists FROM task_creation_receipts r LEFT JOIN tasks t ON t.id=r.task_id WHERE r.source_id=$source ORDER BY r.request_key COLLATE BINARY", new Dictionary<string, object?> { ["$source"] = sourceId }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult<IReadOnlyList<TaskCreationReceiptDto>>.Success(Array.AsReadOnly(result.Value.Select(row => new TaskCreationReceiptDto(row.String("source_id"), row.String("request_key"), Guid.ParseExact(row.String("task_id"), "D"), row.String("payload_fingerprint"), DateTimeOffset.ParseExact(row.String("created_at"), "O", CultureInfo.InvariantCulture), row.Int64("task_exists") == 1)).ToArray())) : OperationResult<IReadOnlyList<TaskCreationReceiptDto>>.Failure(result.Error!);
    }
    internal static Dictionary<string, object?> Values(TaskItemDto t) => new()
    {
        ["$id"] = t.Id.ToString("D"), ["$title"] = t.Title, ["$notes"] = t.Notes, ["$completed"] = t.IsCompleted ? 1 : 0,
        ["$created"] = t.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), ["$updated"] = t.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        ["$revision"] = t.Revision, ["$completedAt"] = Utc(t.CompletedAtUtc), ["$archivedAt"] = Utc(t.ArchivedAtUtc), ["$restoredAt"] = Utc(t.RestoredAtUtc),
        ["$plannedDate"] = t.PlannedDateUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };
    internal static TaskItemDto Map(SqlRow row, bool includeNotes = true) => new(Guid.ParseExact(row.String("id"), "D"), row.String("title"), includeNotes ? row.String("notes") : "", row.Int64("completed") == 1, DateTimeOffset.ParseExact(row.String("created_at"), "O", CultureInfo.InvariantCulture), DateTimeOffset.ParseExact(row.String("updated_at"), "O", CultureInfo.InvariantCulture), row.Int64("revision"))
    { CompletedAtUtc = ReadUtc(row.String("completed_at")), ArchivedAtUtc = ReadUtc(row.String("archived_at")), RestoredAtUtc = ReadUtc(row.String("restored_at")), PlannedDateUtc = ReadDate(row.String("planned_date_utc")) };
    private static string? Utc(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset? ReadUtc(string? value) => value is null ? null : DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture);
    private static DateOnly? ReadDate(string? value) => value is null ? null : DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

internal static class SyncTaskFlatten
{
    public static Dictionary<string, object?> Flat(TaskItemDto task, IReadOnlyList<TaskSyncAttachment>? attachments = null) => new()
    {
        ["id"] = task.Id.ToString(), ["title"] = task.Title, ["notes"] = task.Notes, ["isCompleted"] = task.IsCompleted,
        ["createdAtUtc"] = WireDate(task.CreatedAtUtc), ["updatedAtUtc"] = WireDate(task.UpdatedAtUtc), ["revision"] = task.Revision,
        ["completedAtUtc"] = task.CompletedAtUtc is null ? null : WireDate(task.CompletedAtUtc.Value), ["archivedAtUtc"] = task.ArchivedAtUtc is null ? null : WireDate(task.ArchivedAtUtc.Value), ["restoredAtUtc"] = task.RestoredAtUtc is null ? null : WireDate(task.RestoredAtUtc.Value),
        // v2 任务命令的附件清单：服务端按 id 校验任务引用集合，编辑带服务端附件的任务时必须完整携带。
        ["attachments"] = (attachments ?? []).Where(attachment => !attachment.Deleted)
            .OrderBy(attachment => attachment.AddedAtUtc).ThenBy(attachment => attachment.Id, StringComparer.Ordinal)
            .Select(attachment => new
            {
                id = attachment.Id,
                taskId = task.Id.ToString("D"),
                fileName = attachment.FileName,
                sizeBytes = attachment.SizeBytes,
                sha256 = AttachmentSha256(attachment),
                addedAtUtc = WireDate(attachment.AddedAtUtc),
            }).ToArray(),
    };
    /// <summary>优先使用已记录的哈希；本地已落盘的附件在构建快照时按文件内容算一次小写 hex。</summary>
    private static string AttachmentSha256(TaskSyncAttachment attachment)
    {
        if (!string.IsNullOrWhiteSpace(attachment.Sha256)) return attachment.Sha256.ToLowerInvariant();
        if (string.IsNullOrEmpty(attachment.StoredPath) || !File.Exists(attachment.StoredPath)) return "";
        try
        {
            using var stream = File.OpenRead(attachment.StoredPath);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }
    private static string WireDate(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
internal static class SyncMutation
{
    public static void Record(ITransactionSession session, TaskItemDto task, bool deleted)
    {
        var id = task.Id.ToString();
        var operationId = Guid.NewGuid().ToString("N");
        var attachments = session.Query(new("SELECT id,file_name,stored_path,size_bytes,added_at,server_revision FROM task_attachments WHERE task_id=$task ORDER BY added_at,id", new Dictionary<string, object?> { ["$task"] = task.Id.ToString() }))
            .Select(row =>
            {
                var storedPath = row.String("stored_path");
                var deleted = SqliteTaskAttachmentRepository.IsTombstone(storedPath);
                return new TaskSyncAttachment(row.String("id"), row.String("file_name"), deleted ? "" : storedPath, row.Int64("size_bytes"),
                    DateTimeOffset.Parse(row.String("added_at"), CultureInfo.InvariantCulture), null, deleted, row.Int64("server_revision"));
            }).ToArray();
        var payload = JsonSerializer.Serialize(SyncTaskFlatten.Flat(task, attachments), SyncJson.Options);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var values = new Dictionary<string, object?>
        {
            ["$id"] = id, ["$deleted"] = deleted, ["$revision"] = task.Revision,
            ["$payload"] = payload, ["$now"] = now, ["$operation"] = operationId, ["$key"] = "task." + id,
        };
        session.Execute(new("""
            INSERT INTO task_sync_state(task_id,deleted,tombstone_revision,payload_json,updated_at)
            VALUES($id,$deleted,$revision,$payload,$now)
            ON CONFLICT(task_id) DO UPDATE SET deleted=excluded.deleted,
                tombstone_revision=MAX(task_sync_state.tombstone_revision,excluded.tombstone_revision),
                payload_json=excluded.payload_json,updated_at=excluded.updated_at
            """, values));
        session.Execute(new("""
            INSERT INTO sync_outbox(operation_id,kind,item_key,command_json,deleted,created_at)
            VALUES($operation,'task',$key,$payload,$deleted,$now)
            """, values));
    }
}
internal static class SyncResultExtensions
{
    public static OperationResult Map(this OperationResult<OperationResult> result) => result.IsSuccess ? result.Value : OperationResult.Failure(result.Error!);
}
