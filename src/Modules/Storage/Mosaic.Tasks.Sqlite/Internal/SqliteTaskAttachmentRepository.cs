using System.Globalization;
using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;

namespace Mosaic.Tasks.Sqlite.Internal;

internal sealed class SqliteTaskAttachmentRepository(IDatabaseSession database) : ITaskAttachmentRepository
{
    private const string Columns = "id,task_id,file_name,size_bytes,added_at";
    /// <summary>
    /// 已确认上传到服务端的附件在本地删除时不删行，而把 stored_path 改写为该前缀：
    /// 同步器据此发送带原 server_revision 的 deleted 变更，提交回执后再清理该行。
    /// 用户可见的列表/查找/计数一律过滤这类墓碑，表结构与迁移无需变化。
    /// </summary>
    internal const string TombstonePrefix = "\u0001deleted:";
    internal static bool IsTombstone(string? storedPath) => storedPath is not null && storedPath.StartsWith(TombstonePrefix, StringComparison.Ordinal);
    private static readonly string TombstoneLike = TombstonePrefix + "%";

    public async Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListByTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            $"SELECT {Columns} FROM task_attachments WHERE task_id = $task AND stored_path NOT LIKE $tombstone ORDER BY added_at, id",
            new Dictionary<string, object?> { ["$task"] = taskId.ToString("D"), ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(result.Value.Select(Map).ToArray())
            : OperationResult<IReadOnlyList<TaskAttachmentDto>>.Failure(result.Error!);
    }

    public async Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListAllAsync(CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            $"SELECT {Columns} FROM task_attachments WHERE stored_path NOT LIKE $tombstone ORDER BY added_at, id",
            new Dictionary<string, object?> { ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(result.Value.Select(Map).ToArray())
            : OperationResult<IReadOnlyList<TaskAttachmentDto>>.Failure(result.Error!);
    }

    public async Task<OperationResult> InsertAsync(TaskAttachmentDto attachment, string storedPath, CancellationToken cancellationToken = default)
    {
        var result = await database.ExecuteAsync(new(
            "INSERT INTO task_attachments(id,task_id,file_name,stored_path,size_bytes,added_at) VALUES($id,$task,$name,$path,$size,$added)",
            new Dictionary<string, object?>
            {
                ["$id"] = attachment.Id.ToString("D"),
                ["$task"] = attachment.TaskId.ToString("D"),
                ["$name"] = attachment.FileName,
                ["$path"] = storedPath,
                ["$size"] = attachment.SizeBytes,
                ["$added"] = Utc(attachment.AddedAtUtc)!
            }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }

    public async Task<OperationResult<TaskAttachmentDto?>> FindAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            $"SELECT {Columns} FROM task_attachments WHERE id = $id AND stored_path NOT LIKE $tombstone",
            new Dictionary<string, object?> { ["$id"] = attachmentId.ToString("D"), ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<TaskAttachmentDto?>.Failure(result.Error!);
        var row = result.Value.FirstOrDefault();
        return OperationResult<TaskAttachmentDto?>.Success(row is null ? null : Map(row));
    }

    public async Task<OperationResult<string?>> FindStoredPathAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            "SELECT stored_path FROM task_attachments WHERE id = $id AND stored_path NOT LIKE $tombstone",
            new Dictionary<string, object?> { ["$id"] = attachmentId.ToString("D"), ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<string?>.Failure(result.Error!);
        var row = result.Value.FirstOrDefault();
        return OperationResult<string?>.Success(row?.String("stored_path"));
    }

    public async Task<OperationResult> DeleteAsync(Guid attachmentId, CancellationToken cancellationToken = default)
    {
        // 只要行存在就一律写墓碑，不按 server_revision 区分：已上传字节但任务命令尚未提交
        // （revision 仍为 0）的附件若物理删行，下一轮 PrepareAttachmentsAsync 会从 outbox 载荷
        // 把它重新引用回来。墓碑由同步器在提交回执后按命令实际包含的删除变更清理。
        var result = await database.ExecuteAsync(new("""
            UPDATE task_attachments SET stored_path=$tombstone WHERE id=$id AND stored_path NOT LIKE $tombstone;
            """, new Dictionary<string, object?>
        {
            ["$id"] = attachmentId.ToString("D"), ["$tombstone"] = TombstonePrefix + "removed",
        }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }

    public async Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListExpiredArchivedAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            $"SELECT {"ta." + Columns.Replace(",", ",ta.")} FROM task_attachments ta JOIN tasks t ON t.id = ta.task_id WHERE t.archived_at IS NOT NULL AND t.archived_at <= $cutoff AND ta.stored_path NOT LIKE $tombstone ORDER BY ta.added_at, ta.id",
            new Dictionary<string, object?> { ["$cutoff"] = Utc(cutoffUtc), ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(result.Value.Select(Map).ToArray())
            : OperationResult<IReadOnlyList<TaskAttachmentDto>>.Failure(result.Error!);
    }

    public async Task<OperationResult<long>> CountByTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var result = await database.QueryAsync(new(
            "SELECT COUNT(*) AS count FROM task_attachments WHERE task_id = $task AND stored_path NOT LIKE $tombstone",
            new Dictionary<string, object?> { ["$task"] = taskId.ToString("D"), ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess
            ? OperationResult<long>.Success(result.Value.Count == 0 ? 0 : result.Value[0].Int64("count"))
            : OperationResult<long>.Failure(result.Error!);
    }

    public async Task<OperationResult<IReadOnlyDictionary<Guid, long>>> CountsByTasksAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken cancellationToken = default)
    {
        if (taskIds.Count == 0)
            return OperationResult<IReadOnlyDictionary<Guid, long>>.Success(new Dictionary<Guid, long>());
        var parameters = new Dictionary<string, object?>();
        var names = new string[taskIds.Count];
        var index = 0;
        foreach (var id in taskIds)
        {
            names[index] = "$t" + index;
            parameters[names[index]] = id.ToString("D");
            index++;
        }
        var result = await database.QueryAsync(new(
            $"SELECT task_id, COUNT(*) AS count FROM task_attachments WHERE task_id IN ({string.Join(",", names)}) AND stored_path NOT LIKE $tombstone GROUP BY task_id",
            new Dictionary<string, object?>(parameters) { ["$tombstone"] = TombstoneLike }), cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<IReadOnlyDictionary<Guid, long>>.Failure(result.Error!);
        var counts = new Dictionary<Guid, long>();
        foreach (var row in result.Value)
            counts[Guid.ParseExact(row.String("task_id"), "D")] = row.Int64("count");
        return OperationResult<IReadOnlyDictionary<Guid, long>>.Success(counts);
    }

    private static TaskAttachmentDto Map(SqlRow row) => new(
        Guid.ParseExact(row.String("id"), "D"),
        Guid.ParseExact(row.String("task_id"), "D"),
        row.String("file_name"),
        row.Int64("size_bytes"),
        DateTimeOffset.ParseExact(row.String("added_at"), "O", CultureInfo.InvariantCulture));

    private static string? Utc(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
