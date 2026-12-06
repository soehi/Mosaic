using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Tasks.Sqlite;
using Mosaic.Storage.Sqlite;

namespace Mosaic.Storage.Sqlite.Tests;

/// <summary>
/// 跨端附件在本地库的契约：任务命令必须带附件清单与哈希；快照恢复要投影 task_attachments；
/// 删除服务端附件要保留 server_revision 供同步器发送 deleted 变更。
/// </summary>
public sealed class CrossPlatformAttachmentPersistenceTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string id, Exception ex) { } }
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Task_mutation_payload_carries_attachment_list_with_lowercase_hash()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".bin");
        await File.WriteAllTextAsync(file, "hello");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(taskId, "task", "", false, Now, Now, 1))).IsSuccess);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, taskId, "a.txt", 5, Now), file)).IsSuccess);
            Assert.True((await tasks.Repository.ReplaceAsync(new(taskId, "task", "", false, Now, Now.AddMinutes(1), 2), 1)).IsSuccess);

            var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Last();
            using var payload = JsonDocument.Parse(pending.PayloadJson);
            var item = Assert.Single(payload.RootElement.GetProperty("attachments").EnumerateArray());
            Assert.Equal(attachmentId.ToString("D"), item.GetProperty("id").GetString());
            Assert.Equal(taskId.ToString("D"), item.GetProperty("taskId").GetString());
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("hello"u8.ToArray())).ToLowerInvariant(),
                item.GetProperty("sha256").GetString());
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); File.Delete(file); }
    }

    [Fact]
    public async Task Snapshot_restore_projects_attachments_and_delete_keeps_sync_tombstone()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            var record = new TaskSyncRecord(new(taskId, "restored", "", false, Now, Now, 1), false, 9, null,
                [new(attachmentId.ToString("D"), "remote.txt", "", 7, Now, new string('c', 64), false, 4)]);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([record], "e", 1)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([record], "e", 1, null, null)).IsSuccess);
            Assert.Equal(attachmentId, Assert.Single((await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value).Id);

            Assert.True((await tasks.AttachmentRepository.DeleteAsync(attachmentId)).IsSuccess);
            Assert.Empty((await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value);
            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            var tombstone = Assert.Single(exported.Attachments);
            Assert.True(tombstone.Deleted);
            Assert.Equal(4, tombstone.ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Mark_pushed_advances_new_attachment_revision_for_later_delete()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".bin");
        await File.WriteAllTextAsync(file, "hi");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(taskId, "task", "", false, Now, Now, 1))).IsSuccess);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, taskId, "b.txt", 2, Now), file)).IsSuccess);
            var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Last();
            var command = JsonSerializer.Serialize(new
            {
                protocol = 2, deviceId = "d", kind = "task", key = pending.Key,
                payload = new { id = taskId.ToString("D"), revision = 2, attachments = new[] { new { id = attachmentId.ToString("D") } } },
                deleted = false, baseServerRevision = 0, clientRevision = 2, clientOperationId = pending.OperationId,
            });
            Assert.True((await tasks.SyncStore.FreezePendingCommandAsync(pending.OperationId, command, "account")).IsSuccess);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 5, 1)).IsSuccess);

            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            Assert.Equal(5, Assert.Single(exported.Attachments).ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); File.Delete(file); }
    }

    [Fact]
    public async Task Snapshot_restore_keeps_pending_outbox_attachment_that_is_not_on_server()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".bin");
        await File.WriteAllTextAsync(file, "pending bytes");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            var seed = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now, 1), false, 9, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([seed], "e", 1)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([seed], "e", 1, null, null)).IsSuccess);

            // 服务端已有任务；本地新加一个尚未上传的附件并产生待发命令。
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, taskId, "new.txt", 13, Now), file)).IsSuccess);
            Assert.True((await tasks.Repository.ReplaceAsync(new(taskId, "server task", "", false, Now, Now.AddMinutes(1), 2), 1)).IsSuccess);
            var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Single(item => item.Key == "task." + taskId);
            using (var payload = JsonDocument.Parse(pending.PayloadJson))
                Assert.Equal(attachmentId.ToString("D"),
                    Assert.Single(payload.RootElement.GetProperty("attachments").EnumerateArray()).GetProperty("id").GetString());

            // 再次快照恢复：服务端版本里没有本地新附件。
            var next = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now.AddMinutes(2), 1), false, 10, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([next], "e", 2)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([next], "e", 2, null, null)).IsSuccess);

            Assert.Equal(attachmentId, Assert.Single((await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value).Id);
            Assert.Equal("task." + taskId, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            var kept = Assert.Single(exported.Attachments);
            Assert.Equal(attachmentId.ToString("D"), kept.Id);
            Assert.False(kept.Deleted);
            Assert.Equal(0, kept.ServerRevision);
            Assert.True(File.Exists(file));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); File.Delete(file); }
    }

    [Fact]
    public async Task Snapshot_restore_keeps_outbox_referenced_server_attachment_with_revision()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".bin");
        await File.WriteAllTextAsync(file, "server bytes");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            // 服务端已有附件（server_revision=4）。
            var seed = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now, 1), false, 9, null,
                [new(attachmentId.ToString("D"), "remote.txt", "", 7, Now, new string('c', 64), false, 4)]);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([seed], "e", 1)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([seed], "e", 1, null, null)).IsSuccess);

            // 本地编辑产生待发命令，其载荷引用该 rev>0 服务端附件（仅被 outbox 引用）。
            Assert.True((await tasks.Repository.ReplaceAsync(new(taskId, "server task", "", false, Now, Now.AddMinutes(1), 2), 1)).IsSuccess);
            var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Single(item => item.Key == "task." + taskId);
            using (var payload = JsonDocument.Parse(pending.PayloadJson))
                Assert.Equal(attachmentId.ToString("D"),
                    Assert.Single(payload.RootElement.GetProperty("attachments").EnumerateArray()).GetProperty("id").GetString());

            // 再次快照恢复：服务端清单不含该附件（对端删除尚未在本地投影），但 outbox 仍引用 → 必须保留。
            var next = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now.AddMinutes(2), 1), false, 10, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([next], "e", 2)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([next], "e", 2, null, null)).IsSuccess);

            Assert.Equal(attachmentId, Assert.Single((await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value).Id);
            Assert.Equal("task." + taskId, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            var kept = Assert.Single(exported.Attachments);
            Assert.Equal(attachmentId.ToString("D"), kept.Id);
            Assert.False(kept.Deleted);
            Assert.Equal(4, kept.ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); File.Delete(file); }
    }

    [Fact]
    public async Task ApplyCurrentTask_respects_pending_outbox_and_records_conflict()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            var seed = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now, 1), false, 9, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([seed], "e", 1)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([seed], "e", 1, null, null)).IsSuccess);

            // 本地编辑产生待发命令（基线仍为 9，任务标题为本地编辑）。
            Assert.True((await tasks.Repository.ReplaceAsync(new(taskId, "local edit", "", false, Now, Now.AddMinutes(1), 2), 1)).IsSuccess);

            // 编辑前刷新：服务端已有更高版本 v12，但本地仍有待发编辑 → 不得强制重投影覆盖本地。
            var server = new TaskSyncRecord(new(taskId, "server task", "", false, Now, Now.AddMinutes(2), 1), false, 12, null, []);
            var applied = await tasks.SyncStore.ApplyCurrentTaskAsync(server, "e", respectPendingOutbox: true);

            Assert.True(applied.IsSuccess);
            var kept = (await tasks.SyncStore.GetItemAsync("task", "task." + taskId)).Value!;
            Assert.Equal("local edit", kept.Task.Title);   // 本地待发编辑未被覆盖
            Assert.Equal(9, kept.ServerRevision);          // 基线未前进
            Assert.Equal(1, (await tasks.SyncStore.ConflictsAsync()).Value); // 记录了一条冲突

            // 附件冲突恢复路径仍强制重投影：respectPendingOutbox 默认 false 时按服务端覆盖。
            var forced = await tasks.SyncStore.ApplyCurrentTaskAsync(server, "e");
            Assert.True(forced.IsSuccess);
            var reprojected = (await tasks.SyncStore.GetItemAsync("task", "task." + taskId)).Value!;
            Assert.Equal("server task", reprojected.Task.Title);
            Assert.Equal(12, reprojected.ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Mark_pushed_cleans_only_tombstones_in_the_frozen_command()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            var seed = new TaskSyncRecord(new(taskId, "task", "", false, Now, Now, 1), false, 5, null,
            [
                new(first.ToString("D"), "first.txt", "", 3, Now, new string('1', 64), false, 4),
                new(second.ToString("D"), "second.txt", "", 3, Now, new string('2', 64), false, 4),
            ]);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([seed], "e", 1)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([seed], "e", 1, null, null)).IsSuccess);
            Assert.True((await tasks.Repository.ReplaceAsync(new(taskId, "task", "", false, Now, Now.AddMinutes(1), 2), 1)).IsSuccess);
            var pending = (await tasks.SyncStore.ListPendingAsync()).Value.Single(item => item.Key == "task." + taskId);

            // 两个附件都记为墓碑，但本轮的冻结命令只包含 first 的删除变更。
            Assert.True((await tasks.AttachmentRepository.DeleteAsync(first)).IsSuccess);
            Assert.True((await tasks.AttachmentRepository.DeleteAsync(second)).IsSuccess);
            var command = JsonSerializer.Serialize(new
            {
                protocol = 2, deviceId = "d", kind = "task", key = pending.Key,
                payload = new { id = taskId.ToString("D"), revision = 2, attachments = Array.Empty<object>() },
                deleted = false, baseServerRevision = 5, clientRevision = 2, clientOperationId = pending.OperationId,
                attachments = new[] { new { id = first.ToString("D"), baseServerRevision = 4, deleted = true } },
            });
            Assert.True((await tasks.SyncStore.FreezePendingCommandAsync(pending.OperationId, command, "account")).IsSuccess);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 6, 1)).IsSuccess);

            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            var remaining = Assert.Single(exported.Attachments);
            Assert.Equal(second.ToString("D"), remaining.Id);
            Assert.True(remaining.Deleted);
            Assert.Equal(4, remaining.ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Deleting_uncommitted_uploaded_attachment_records_a_tombstone_not_a_row_delete()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-cross-attachment", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var taskId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var file = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".bin");
        await File.WriteAllTextAsync(file, "staged");
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(taskId, "task", "", false, Now, Now, 1))).IsSuccess);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, taskId, "staged.bin", 6, Now), file)).IsSuccess);

            // 附件字节已上传但任务命令未提交时 server_revision 仍是 0；删除必须留墓碑。
            Assert.True((await tasks.AttachmentRepository.DeleteAsync(attachmentId)).IsSuccess);
            Assert.Empty((await tasks.AttachmentRepository.ListByTaskAsync(taskId)).Value);
            var exported = Assert.Single((await tasks.Sync.ExportAsync()).Value);
            var tombstone = Assert.Single(exported.Attachments);
            Assert.Equal(attachmentId.ToString("D"), tombstone.Id);
            Assert.True(tombstone.Deleted);
            Assert.Equal(0, tombstone.ServerRevision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); File.Delete(file); }
    }
}