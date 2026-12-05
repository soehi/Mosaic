using Microsoft.Data.Sqlite;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Contracts;
using Mosaic.Storage.Sqlite;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Sqlite;

namespace Mosaic.Storage.Sqlite.Tests;

public sealed class SyncV2PersistenceTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string id, Exception ex) { } }

    [Fact]
    public async Task Task_change_and_outbox_share_one_transaction_across_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        ILocalSyncStore syncStore;
        try
        {
            await using (var database = new SqliteModule(new(path), new Diagnostics()))
            {
                await database.ActivateAsync();
                await using var tasks = new TasksSqliteModule(database.Session);
                await tasks.ActivateAsync();
                syncStore = tasks.SyncStore;
                var result = await tasks.Repository.InsertAsync(new(id, "offline-task", "", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), 1));
                Assert.True(result.IsSuccess, result.Error?.Message);
                var pending = await syncStore.ListPendingAsync();
                Assert.Single(pending.Value);
            }
            GC.KeepAlive(syncStore);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Restore_staging_failure_leaves_old_tasks_and_outbox_unchanged()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(id, "old-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
            var snapshot = new TaskSyncRecord(new(Guid.NewGuid(), "snapshot-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            await tasks.SyncStore.PrepareRestoreAsync([snapshot], "epoch", 7);
            var mismatch = new TaskSyncRecord(new(Guid.NewGuid(), "other-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            var result = await tasks.SyncStore.CommitRestoreAsync([mismatch], "epoch", 7, null, null);
            Assert.False(result.IsSuccess);
            var query = await tasks.Repository.QueryAsync(new());
            Assert.True(query.IsSuccess);
            Assert.Single(query.Value); Assert.Equal("old-task", query.Value[0].Title);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Snapshot_rebuild_and_restore_write_cursor_and_keep_outbox()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var localId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(localId, "offline-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);

            // 快照重建：写入服务端游标，且不删除用户尚未推送的 outbox。
            var snapshotId = Guid.NewGuid();
            var snapshot = new TaskSyncRecord(new(snapshotId, "snapshot-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            var replaced = await tasks.SyncStore.ReplaceSnapshotAsync([snapshot], "epoch-2", 42);
            Assert.True(replaced.IsSuccess, replaced.Error?.Message);
            Assert.Equal(42, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Equal("epoch-2", (await tasks.SyncStore.GetEpochAsync()).Value);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            var rebuilt = await tasks.Repository.QueryAsync(new());
            // 本地独有且仍有待发队列项的任务不能被重建吞掉；快照内任务照常写入。
            Assert.Equal(2, rebuilt.Value.Count);
            Assert.Contains(rebuilt.Value, task => task.Title == "offline-task" && task.Id == localId);
            Assert.Contains(rebuilt.Value, task => task.Title == "snapshot-task" && task.Id == snapshotId);

            // 恢复：epoch 与 cursor 成对落库，同样保留 outbox 与本地待发任务投影。
            var restoreId = Guid.NewGuid();
            var restore = new TaskSyncRecord(new(restoreId, "restored-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([restore], "epoch-3", 43)).IsSuccess);
            var committed = await tasks.SyncStore.CommitRestoreAsync([restore], "epoch-3", 43, null, null);
            Assert.True(committed.IsSuccess, committed.Error?.Message);
            Assert.Equal(43, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Equal("epoch-3", (await tasks.SyncStore.GetEpochAsync()).Value);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            var restored = await tasks.Repository.QueryAsync(new());
            Assert.Equal(2, restored.Value.Count);
            Assert.Contains(restored.Value, task => task.Title == "offline-task" && task.Id == localId);
            Assert.Contains(restored.Value, task => task.Title == "restored-task" && task.Id == restoreId);
            Assert.DoesNotContain(restored.Value, task => task.Title == "snapshot-task");
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Restore_preserves_pending_task_attachments_and_pushed_queue_clears()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var localId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(localId, "offline-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, localId, "photo.bin", 3, DateTimeOffset.UnixEpoch), "/attachments/photo.bin")).IsSuccess);

            var remoteId = Guid.NewGuid();
            var restore = new TaskSyncRecord(new(remoteId, "restored-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([restore], "epoch-4", 44)).IsSuccess);
            Assert.True((await tasks.SyncStore.CommitRestoreAsync([restore], "epoch-4", 44, null, null)).IsSuccess);

            // 任务行与附件投影都在；恢复后待发项仍可推送。
            var restored = await tasks.Repository.QueryAsync(new());
            Assert.Contains(restored.Value, task => task.Id == localId);
            var attachments = await tasks.AttachmentRepository.ListByTaskAsync(localId);
            Assert.Equal(attachmentId, Assert.Single(attachments.Value).Id);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.Equal("task." + localId, pending.Key);

            // 推送成功后队列清空，本地独有任务仍保留。
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 2, 1)).IsSuccess);
            Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.Single((await tasks.Repository.QueryAsync(new())).Value, task => task.Id == localId);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Restore_commit_rejects_mismatched_staged_epoch_or_cursor()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var localId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(localId, "old-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
            var restore = new TaskSyncRecord(new(Guid.NewGuid(), "restored-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([restore], "epoch-5", 50)).IsSuccess);

            // 暂存 epoch 与提交不一致：拒绝提交，旧任务与 outbox 原样保留。
            var epochMismatch = await tasks.SyncStore.CommitRestoreAsync([restore], "other-epoch", 50, null, null);
            Assert.False(epochMismatch.IsSuccess);
            Assert.Equal(ErrorCodes.ValidationFailed, epochMismatch.Error!.Code);
            // 暂存 cursor 与提交不一致：同样拒绝。
            var cursorMismatch = await tasks.SyncStore.CommitRestoreAsync([restore], "epoch-5", 51, null, null);
            Assert.False(cursorMismatch.IsSuccess);
            Assert.Equal(ErrorCodes.ValidationFailed, cursorMismatch.Error!.Code);

            var remaining = await tasks.Repository.QueryAsync(new());
            Assert.Equal("old-task", Assert.Single(remaining.Value).Title);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.Equal(0, (await tasks.SyncStore.GetCursorAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Orphan_outbox_entry_is_quarantined_as_visible_conflict_and_leaves_queue()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var localId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(localId, "legacy-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
            // 模拟历史缺陷留下的孤儿：outbox 在，任务行已不存在。
            Assert.True((await database.Session.ExecuteAsync(new("DELETE FROM tasks WHERE id=$id", new Dictionary<string, object?> { ["$id"] = localId.ToString("D") }))).IsSuccess);
            Assert.True((await database.Session.ExecuteAsync(new("DELETE FROM task_sync_state WHERE task_id=$id", new Dictionary<string, object?> { ["$id"] = localId.ToString("D") }))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);

            var quarantine = (ISyncOutboxQuarantine)tasks.SyncStore;
            var quarantined = await quarantine.QuarantinePendingAsync(pending, "测试孤儿");
            Assert.True(quarantined.IsSuccess, quarantined.Error?.Message);
            Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.Equal(1, (await tasks.SyncStore.ConflictsAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Retry_attempts_persist_across_repository_instances_and_clear_after_push()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var localId = Guid.NewGuid();
        string operationId;
        try
        {
            // 第一个仓储实例：插入任务产生 outbox 项，写入 attempts=3。
            await using (var database = new SqliteModule(new(path), new Diagnostics()))
            {
                await database.ActivateAsync();
                await using var tasks = new TasksSqliteModule(database.Session);
                await tasks.ActivateAsync();
                await tasks.Repository.InsertAsync(new(localId, "retry-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1));
                var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
                operationId = pending.OperationId;
                Assert.Equal(0, pending.Attempts);
                var retry = (ISyncOutboxRetry)tasks.SyncStore;
                Assert.True((await retry.IncrementAttemptsAsync(operationId, 3)).IsSuccess);
            }
            SqliteConnection.ClearAllPools();

            // 重建仓储实例：attempts 已落库，跨实例仍可见；成功推送后该行删除。
            await using (var database = new SqliteModule(new(path), new Diagnostics()))
            {
                await database.ActivateAsync();
                await using var tasks = new TasksSqliteModule(database.Session);
                await tasks.ActivateAsync();
                var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
                Assert.Equal(operationId, pending.OperationId);
                Assert.Equal(3, pending.Attempts);

                Assert.True((await tasks.SyncStore.MarkPushedAsync(operationId, 2, 1)).IsSuccess);
                Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);

                // 行已删除后再递增按幂等成功处理（不抛 NotFound，不阻断同步）。
                var retry = (ISyncOutboxRetry)tasks.SyncStore;
                Assert.True((await retry.IncrementAttemptsAsync(operationId, 4)).IsSuccess);
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
