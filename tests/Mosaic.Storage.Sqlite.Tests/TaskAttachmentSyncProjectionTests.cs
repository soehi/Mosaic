using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
using Mosaic.Storage.Sqlite;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Tasks.Sqlite;

namespace Mosaic.Storage.Sqlite.Tests;

/// <summary>
/// 任务附件投影契约：
/// 增量拉取页的任务记录以载荷 attachments 数组为准（客户端 Records 解析后标记为权威清单）。
/// 投影必须按完整清单新增/更新元数据、删除不在清单中的已同步行；历史/迁移载荷缺该数组时
/// （非权威）必须保留本地行。修复前 Records 只读空的 item.AttachmentList，投影把空清单当
/// “服务端无附件”，每轮同步清空已同步附件，桌面端只剩最新附件而手机端仍有全部。
/// </summary>
public sealed class TaskAttachmentSyncProjectionTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string id, Exception ex) { } }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public async Task Sync_pull_payload_replay_keeps_local_attachment_projection()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-attachment-projection", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var file1 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        var file2 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        var file3 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(file1, "first");
        await File.WriteAllTextAsync(file2, "second");
        await File.WriteAllTextAsync(file3, "third");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();

            // 新建任务（手机端可见的空任务）。
            var task = new TaskItemDto(taskId, "附件缩水复现", "", false, Now, Now, 1);
            Assert.True((await tasks.Repository.InsertAsync(task)).IsSuccess);
            await PushAsync(tasks, taskId, 1);

            // 暂存附件 1 后保存：附件行 + 任务命令（载荷含完整附件清单）。
            task = await AddAttachmentAsync(tasks, task, first, "notes.txt", file1);
            AssertIds([first], await PendingAttachmentIdsAsync(tasks, taskId));
            await PushAsync(tasks, taskId, 2);
            // 服务端增量页回放同一版本记录：载荷 attachments 是完整清单。
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(task, 2, (first, "notes.txt"))], 1, "epoch", null)).IsSuccess);
            Assert.Equal(1, await AttachmentRowCountAsync(database, taskId));
            AssertIds([first], await ListedAttachmentIdsAsync(tasks, taskId));

            // 再拖入第二个文件：同步后不应把附件 1 清掉。
            task = await AddAttachmentAsync(tasks, task, second, "second.txt", file2);
            AssertIds([first, second], await PendingAttachmentIdsAsync(tasks, taskId));
            await PushAsync(tasks, taskId, 3);
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(task, 3, (first, "notes.txt"), (second, "second.txt"))], 2, "epoch", null)).IsSuccess);
            Assert.Equal(2, await AttachmentRowCountAsync(database, taskId));
            AssertIds([first, second], await ListedAttachmentIdsAsync(tasks, taskId));

            // 再次上传同一个文件：同文件名也必须生成独立 id 与记录。
            task = await AddAttachmentAsync(tasks, task, third, "notes.txt", file3);
            AssertIds([first, second, third], await PendingAttachmentIdsAsync(tasks, taskId));
            await PushAsync(tasks, taskId, 4);
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(task, 4, (first, "notes.txt"), (second, "second.txt"), (third, "notes.txt"))], 3, "epoch", null)).IsSuccess);
            Assert.Equal(3, await AttachmentRowCountAsync(database, taskId));
            var listed = await ListedAttachmentIdsAsync(tasks, taskId);
            Assert.Equal(3, listed.Count);
            Assert.Equal(3, listed.Distinct().Count());
            AssertIds([first, second, third], listed);

            // 删除其中一个：只删该 id，同步一轮后仍然只剩两个。
            Assert.True((await tasks.AttachmentRepository.DeleteAsync(second)).IsSuccess);
            task = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = task.Revision + 1 };
            Assert.True((await tasks.Repository.ReplaceAsync(task, task.Revision - 1)).IsSuccess);
            await PushAsync(tasks, taskId, 5, deletedAttachment: second);
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(task, 5, (first, "notes.txt"), (third, "notes.txt"))], 4, "epoch", null)).IsSuccess);
            Assert.Equal(2, await AttachmentRowCountAsync(database, taskId));
            AssertIds([first, third], await ListedAttachmentIdsAsync(tasks, taskId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Remote_added_attachment_is_projected_as_metadata_only()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-attachment-projection", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(file, "local");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();

            var task = new TaskItemDto(taskId, "对端新增", "", false, Now, Now, 1);
            Assert.True((await tasks.Repository.InsertAsync(task)).IsSuccess);
            await PushAsync(tasks, taskId, 1);
            task = await AddAttachmentAsync(tasks, task, local, "local.txt", file);
            await PushAsync(tasks, taskId, 2);

            // 手机端新增一个附件后推送：桌面拉到的任务载荷清单为 [local, remote]。
            var next = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = task.Revision + 1 };
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(next, 3, (local, "local.txt"), (remote, "phone.txt"))], 1, "epoch", null)).IsSuccess);

            Assert.Equal(2, await AttachmentRowCountAsync(database, taskId));
            AssertIds([local, remote], await ListedAttachmentIdsAsync(tasks, taskId));
            Assert.Equal("", await StoredPathAsync(database, remote));
            Assert.NotEqual("", await StoredPathAsync(database, local));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Remote_deleted_attachment_row_is_removed_from_projection()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-attachment-projection", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var file1 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        var file2 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(file1, "first");
        await File.WriteAllTextAsync(file2, "second");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();

            var task = new TaskItemDto(taskId, "对端删除", "", false, Now, Now, 1);
            Assert.True((await tasks.Repository.InsertAsync(task)).IsSuccess);
            await PushAsync(tasks, taskId, 1);
            task = await AddAttachmentAsync(tasks, task, first, "first.txt", file1);
            task = await AddAttachmentAsync(tasks, task, second, "second.txt", file2);
            await PushAsync(tasks, taskId, 3);

            // 手机端删除 second 后推送：载荷清单只剩 [first]。
            var next = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = task.Revision + 1 };
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([Pull(next, 4, (first, "first.txt"))], 1, "epoch", null)).IsSuccess);

            Assert.Equal(1, await AttachmentRowCountAsync(database, taskId));
            AssertIds([first], await ListedAttachmentIdsAsync(tasks, taskId));
            Assert.Null(await StoredPathAsync(database, second));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Legacy_payload_without_attachment_list_does_not_shrink_projection()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-attachment-projection", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var file1 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        var file2 = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(file1, "first");
        await File.WriteAllTextAsync(file2, "second");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();

            var task = new TaskItemDto(taskId, "历史载荷", "", false, Now, Now, 1);
            Assert.True((await tasks.Repository.InsertAsync(task)).IsSuccess);
            await PushAsync(tasks, taskId, 1);
            task = await AddAttachmentAsync(tasks, task, first, "first.txt", file1);
            task = await AddAttachmentAsync(tasks, task, second, "second.txt", file2);
            await PushAsync(tasks, taskId, 3);

            // 历史/迁移载荷没有 attachments 数组：Records 标记为非权威，不得据此删除本地行。
            var next = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = task.Revision + 1 };
            var legacy = new TaskSyncRecord(next, false, 4, null, []);
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([legacy], 1, "epoch", null)).IsSuccess);

            Assert.Equal(2, await AttachmentRowCountAsync(database, taskId));
            AssertIds([first, second], await ListedAttachmentIdsAsync(tasks, taskId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Payload_projection_keeps_real_attachment_revision_for_later_deletion()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-attachment-projection", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var old = Guid.NewGuid();
        var added = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".txt");
        await File.WriteAllTextAsync(file, "old");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();

            var task = new TaskItemDto(taskId, "附件版本", "", false, Now, Now, 1);
            Assert.True((await tasks.Repository.InsertAsync(task)).IsSuccess);
            await PushAsync(tasks, taskId, 1);
            task = await AddAttachmentAsync(tasks, task, old, "old.txt", file);
            await PushAsync(tasks, taskId, 2); // old 附件真实版本 2。

            // 任务随后推进到 rev3；拉回的载荷清单 [old, added]，added 是同页附件变更的真实版本 4。
            // old 未带 serverRevision 且同页无变更：版本未知记 0，不得用任务版本 3 覆盖本地真实 2。
            var next = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = 3 };
            var pull = PullAuthoritative(next, 3, (old, "old.txt", 0L), (added, "added.txt", 4L));
            Assert.True((await tasks.SyncStore.ApplyChangesAsync([pull], 1, "epoch", null)).IsSuccess);

            Assert.Equal(2, await AttachmentRowCountAsync(database, taskId));
            Assert.Equal(2, await AttachmentRevisionAsync(database, old));
            Assert.Equal(4, await AttachmentRevisionAsync(database, added));

            // 删除较早同步的附件：墓碑必须保留真实基准 2，后续命令的 baseServerRevision 才是 2（不是 3）。
            Assert.True((await tasks.AttachmentRepository.DeleteAsync(old)).IsSuccess);
            var deleted = next with { UpdatedAtUtc = next.UpdatedAtUtc.AddMinutes(1), Revision = 4 };
            Assert.True((await tasks.Repository.ReplaceAsync(deleted, next.Revision)).IsSuccess);
            Assert.Equal(2, await AttachmentRevisionAsync(database, old));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>增量页任务记录：载荷 attachments 是完整清单，解析后标记为权威。</summary>
    private static TaskSyncRecord Pull(TaskItemDto task, long serverRevision, params (Guid Id, string FileName)[] attachments) =>
        new(task, false, serverRevision, null,
            attachments.Select((item, index) => new TaskSyncAttachment(item.Id.ToString("D"), item.FileName, "", 0, task.UpdatedAtUtc.AddMinutes(index), null, false, serverRevision)).ToArray())
        {
            AttachmentsAuthoritative = true,
        };

    private static TaskSyncRecord PullAuthoritative(TaskItemDto task, long serverRevision, params (Guid Id, string FileName, long Revision)[] attachments) =>
        new(task, false, serverRevision, null,
            attachments.Select((item, index) => new TaskSyncAttachment(item.Id.ToString("D"), item.FileName, "", 0, task.UpdatedAtUtc.AddMinutes(index), null, false, item.Revision)).ToArray())
        {
            AttachmentsAuthoritative = true,
        };

    private static async Task<TaskItemDto> AddAttachmentAsync(TasksSqliteModule tasks, TaskItemDto task, Guid attachmentId, string fileName, string sourcePath)
    {
        Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, task.Id, fileName, new FileInfo(sourcePath).Length, task.UpdatedAtUtc), sourcePath)).IsSuccess);
        var next = task with { UpdatedAtUtc = task.UpdatedAtUtc.AddMinutes(1), Revision = task.Revision + 1 };
        Assert.True((await tasks.Repository.ReplaceAsync(next, task.Revision)).IsSuccess);
        return next;
    }

    /// <summary>模拟服务端接单：冻结命令（含载荷与本次附件变更）后推进本地基线。</summary>
    private static async Task PushAsync(TasksSqliteModule tasks, Guid taskId, long serverRevision, Guid? deletedAttachment = null)
    {
        var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Where(item => item.Key == "task." + taskId).ToArray();
        Assert.NotEmpty(pending);
        foreach (var item in pending)
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            object[] changes = deletedAttachment is null
                ? []
                : [new Dictionary<string, object?> { ["id"] = deletedAttachment.Value.ToString("D"), ["deleted"] = true }];
            var command = JsonSerializer.Serialize(new { deleted = item.Deleted, payload = payload.RootElement, attachments = changes });
            Assert.True((await tasks.SyncStore.FreezePendingCommandAsync(item.OperationId, command, "test-account")).IsSuccess);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(item.OperationId, serverRevision)).IsSuccess);
        }
    }

    private static void AssertIds(Guid[] expected, IEnumerable<Guid> actual) =>
        Assert.Equal(
            expected.OrderBy(id => id.ToString("D")).ToArray(),
            actual.OrderBy(id => id.ToString("D")).ToArray());

    private static async Task<IReadOnlyList<Guid>> PendingAttachmentIdsAsync(TasksSqliteModule tasks, Guid taskId)
    {
        var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Single(item => item.Key == "task." + taskId);
        using var payload = JsonDocument.Parse(pending.PayloadJson);
        return payload.RootElement.GetProperty("attachments").EnumerateArray()
            .Select(item => Guid.Parse(item.GetProperty("id").GetString()!))
            .ToArray();
    }

    private static async Task<IReadOnlyList<Guid>> ListedAttachmentIdsAsync(TasksSqliteModule tasks, Guid taskId) =>
        (await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value.Select(item => item.Id).ToArray();

    private static async Task<long> AttachmentRowCountAsync(SqliteModule database, Guid taskId)
    {
        var rows = await database.Session.QueryAsync(new("SELECT COUNT(*) AS total FROM task_attachments WHERE task_id=$id",
            new Dictionary<string, object?> { ["$id"] = taskId.ToString("D") }));
        Assert.True(rows.IsSuccess, rows.Error?.Message);
        return rows.Value.Single().Int64("total");
    }

    private static async Task<string?> StoredPathAsync(SqliteModule database, Guid attachmentId)
    {
        var rows = await database.Session.QueryAsync(new("SELECT stored_path FROM task_attachments WHERE id=$id",
            new Dictionary<string, object?> { ["$id"] = attachmentId.ToString("D") }));
        Assert.True(rows.IsSuccess, rows.Error?.Message);
        return rows.Value.Count == 0 ? null : (string?)rows.Value.Single().Value(0);
    }

    private static async Task<long> AttachmentRevisionAsync(SqliteModule database, Guid attachmentId)
    {
        var rows = await database.Session.QueryAsync(new("SELECT server_revision FROM task_attachments WHERE id=$id",
            new Dictionary<string, object?> { ["$id"] = attachmentId.ToString("D") }));
        Assert.True(rows.IsSuccess, rows.Error?.Message);
        return Assert.Single(rows.Value).Int64("server_revision");
    }
}