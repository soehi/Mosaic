using Microsoft.Data.Sqlite;
using Mosaic.Tasks.Persistence.Contracts;
using Mosaic.Contracts;
using Mosaic.Storage.Contracts;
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
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 2)).IsSuccess);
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
    public async Task Original_tombstone_crash_no_longer_throws_key_not_found()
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
            // 复现生产崩溃前置：本地已有已同步行（server_revision>0、deleted=0）。
            Assert.True((await tasks.Repository.InsertAsync(new(id, "已完成任务", "", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);

            // 原缺陷：查询未选 deleted，此处 local[0].Int64("deleted") 抛 KeyNotFoundException。
            var tombstone = new TaskSyncRecord(new(id, "已完成任务", "", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            var applied = await tasks.SyncStore.ApplyChangesAsync([tombstone], 2, "epoch", null);
            Assert.True(applied.IsSuccess, applied.Error?.Message);
            Assert.Equal(0, (await tasks.SyncStore.ConflictsAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Incremental_tombstone_deletes_synced_task_and_attachments()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(id, "手机端完成任务", "", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);
            Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, id, "photo.bin", 3, DateTimeOffset.UnixEpoch), "/attachments/photo.bin")).IsSuccess);

            // 增量同步收到服务端墓碑、本地无待发 outbox：删除任务与附件投影并成功返回。
            var tombstone = new TaskSyncRecord(new(id, "手机端完成任务", "", true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            var applied = await tasks.SyncStore.ApplyChangesAsync([tombstone], 2, "epoch", null);
            Assert.True(applied.IsSuccess, applied.Error?.Message);
            Assert.Empty((await tasks.Repository.QueryAsync(new())).Value);
            Assert.Empty((await tasks.AttachmentRepository.ListByTaskAsync(id)).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Incremental_tombstone_with_pending_edit_records_conflict_and_keeps_task()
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
            Assert.True((await tasks.Repository.InsertAsync(new(id, "任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);

            // 本地有待发编辑：服务端墓碑不得静默覆盖本地意图。
            Assert.True((await tasks.Repository.ReplaceAsync(new(id, "本地编辑", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2), 2), 1)).IsSuccess);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);

            var tombstone = new TaskSyncRecord(new(id, "服务端已删除", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            var applied = await tasks.SyncStore.ApplyChangesAsync([tombstone], 2, "epoch", null);
            Assert.True(applied.IsSuccess, applied.Error?.Message);
            Assert.Equal(1, (await tasks.SyncStore.ConflictsAsync()).Value);
            Assert.Equal("本地编辑", Assert.Single((await tasks.Repository.QueryAsync(new())).Value).Title);
            Assert.Equal("task." + id, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    // ── N43：真实 Sqlite 固化墓碑→更高存活 revision（跨设备撤销删除）的 undelete 回归 ──
    [Fact]
    public async Task Incremental_live_change_after_tombstone_rebuilds_task_and_attachments()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(id, "原始任务", "原始备注", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);
            Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, id, "photo.bin", 3, DateTimeOffset.UnixEpoch), "/attachments/photo.bin")).IsSuccess);

            // 服务端墓碑 rev2：任务行与附件投影删除，同步状态保留墓碑（deleted=1、server_revision=2）。
            var tombstone = new TaskSyncRecord(new(id, "原始任务", "原始备注", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            var deleted = await tasks.SyncStore.ApplyChangesAsync([tombstone], 2, "epoch", null);
            Assert.True(deleted.IsSuccess, deleted.Error?.Message);
            Assert.Empty((await tasks.Repository.QueryAsync(new())).Value);
            Assert.Empty((await tasks.AttachmentRepository.ListByTaskAsync(id)).Value);
            var tombstoned = await tasks.SyncStore.GetItemAsync("task", "task." + id);
            Assert.True(tombstoned.IsSuccess, tombstoned.Error?.Message);
            Assert.NotNull(tombstoned.Value);
            Assert.True(tombstoned.Value.Deleted);
            Assert.Equal(2, tombstoned.Value.ServerRevision);

            // 跨设备撤销删除产生存活 rev3 + 权威附件清单：任务行重建、字段取 rev3、附件重新投影。
            var revived = new TaskSyncRecord(
                new(id, "撤销删除后的任务", "撤销后的备注", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(3), 3),
                false, 3, null,
                [new TaskSyncAttachment(attachmentId.ToString("D"), "photo.bin", "", 3, DateTimeOffset.UnixEpoch, null, false, 3)])
            { AttachmentsAuthoritative = true };
            var applied = await tasks.SyncStore.ApplyChangesAsync([revived], 3, "epoch", null);
            Assert.True(applied.IsSuccess, applied.Error?.Message);

            var rebuilt = Assert.Single((await tasks.Repository.QueryAsync(new())).Value);
            Assert.Equal(id, rebuilt.Id);
            Assert.Equal("撤销删除后的任务", rebuilt.Title);
            Assert.Equal("撤销后的备注", rebuilt.Notes);
            Assert.Equal(3, rebuilt.Revision);
            var current = await tasks.SyncStore.GetItemAsync("task", "task." + id);
            Assert.True(current.IsSuccess, current.Error?.Message);
            Assert.NotNull(current.Value);
            Assert.False(current.Value.Deleted);
            Assert.Equal(3, current.Value.ServerRevision);
            var attachment = Assert.Single((await tasks.AttachmentRepository.ListByTaskAsync(id)).Value);
            Assert.Equal(attachmentId, attachment.Id);
            Assert.Equal(3, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Equal(0, (await tasks.SyncStore.ConflictsAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    // ── N43：真实 Sqlite 固化“本地待发编辑 + 对端更高存活版本”的冲突语义 ──
    [Fact]
    public async Task Incremental_live_change_with_pending_edit_records_conflict_and_keeps_local()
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
            Assert.True((await tasks.Repository.InsertAsync(new(id, "原始任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);
            Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);

            // 本地已同步 rev1 后产生待发编辑 rev2：tasks 投影与 outbox 前进，服务端基线仍为 1。
            Assert.True((await tasks.Repository.ReplaceAsync(new(id, "本地编辑", "本地备注", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2), 2), 1)).IsSuccess);
            Assert.Equal("task." + id, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);

            // 对端存活 rev3（服务端已有更高版本）：不得覆盖本地待发编辑，只记一条冲突并保留投影与 outbox。
            var remote = new TaskSyncRecord(new(id, "服务端新标题", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(3), 3), false, 3, null, [])
            { AttachmentsAuthoritative = true };
            var applied = await tasks.SyncStore.ApplyChangesAsync([remote], 3, "epoch", null);
            Assert.True(applied.IsSuccess, applied.Error?.Message);

            Assert.Equal("本地编辑", Assert.Single((await tasks.Repository.QueryAsync(new())).Value).Title);
            Assert.Equal(1, (await tasks.SyncStore.ConflictsAsync()).Value);
            Assert.Equal("task." + id, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
            Assert.Equal(3, (await tasks.SyncStore.GetCursorAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Snapshot_tombstone_keeps_pending_task_and_deletes_pushed_task()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pendingId = Guid.NewGuid();
        var syncedId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(pendingId, "待发任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            Assert.True((await tasks.Repository.InsertAsync(new(syncedId, "已同步任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var syncedPending = (await tasks.SyncStore.ListPendingAsync()).Value.Single(item => item.Key == "task." + syncedId);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(syncedPending.OperationId, 1)).IsSuccess);

            // 快照/备份重建含墓碑：本地有 pending 的任务保留，无 pending 的任务删除。
            var tombstones = new[]
            {
                new TaskSyncRecord(new(pendingId, "待发任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []),
                new TaskSyncRecord(new(syncedId, "已同步任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []),
            };
            var replaced = await tasks.SyncStore.ReplaceSnapshotAsync(tombstones, "epoch-2", 10);
            Assert.True(replaced.IsSuccess, replaced.Error?.Message);
            var remaining = Assert.Single((await tasks.Repository.QueryAsync(new())).Value);
            Assert.Equal(pendingId, remaining.Id);
            Assert.Equal("task." + pendingId, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Restore_snapshot_tombstone_keeps_pending_task_and_advances_cursor()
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
            Assert.True((await tasks.Repository.InsertAsync(new(id, "待发任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);

            // 手动“从备份恢复”：服务端快照含该任务墓碑，但本地仍有待发 outbox → 保留任务与队列项。
            var tombstone = new TaskSyncRecord(new(id, "待发任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([tombstone], "epoch-r", 42)).IsSuccess);
            var restored = await tasks.SyncStore.CommitRestoreAsync([tombstone], "epoch-r", 42, null, null);
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(42, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Equal("epoch-r", (await tasks.SyncStore.GetEpochAsync()).Value);
            Assert.Equal(id, Assert.Single((await tasks.Repository.QueryAsync(new())).Value).Id);
            Assert.Equal("task." + id, Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value).Key);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Restore_snapshot_tombstone_without_pending_deletes_task_and_attachments()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(id, "已同步任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1))).IsSuccess);
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 1)).IsSuccess);
            Assert.True((await tasks.AttachmentRepository.InsertAsync(new(attachmentId, id, "photo.bin", 3, DateTimeOffset.UnixEpoch), "/attachments/photo.bin")).IsSuccess);

            var tombstone = new TaskSyncRecord(new(id, "已同步任务", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 2), true, 2, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([tombstone], "epoch-r", 43)).IsSuccess);
            var restored = await tasks.SyncStore.CommitRestoreAsync([tombstone], "epoch-r", 43, null, null);
            Assert.True(restored.IsSuccess, restored.Error?.Message);
            Assert.Equal(43, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Empty((await tasks.Repository.QueryAsync(new())).Value);
            Assert.Empty((await tasks.AttachmentRepository.ListByTaskAsync(id)).Value);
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

                Assert.True((await tasks.SyncStore.MarkPushedAsync(operationId, 2)).IsSuccess);
                Assert.Empty((await tasks.SyncStore.ListPendingAsync()).Value);

                // 行已删除后再递增按幂等成功处理（不抛 NotFound，不阻断同步）。
                var retry = (ISyncOutboxRetry)tasks.SyncStore;
                Assert.True((await retry.IncrementAttemptsAsync(operationId, 4)).IsSuccess);
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Sync_projection_does_not_clear_local_planned_date()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        var plan = new DateOnly(2026, 12, 21);
        var epoch = DateTimeOffset.UnixEpoch;
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            Assert.True((await tasks.Repository.InsertAsync(new(id, "local-plan", "", false, epoch, epoch, 1) { PlannedDateUtc = plan })).IsSuccess);

            // 服务端单任务重投影：标题被权威值覆盖，本地计划日期必须保留。
            var server = new TaskSyncRecord(new(id, "server-title", "", false, epoch, epoch, 5), false, 5, null, []);
            var applied = await tasks.SyncStore.ApplyCurrentTaskAsync(server, "epoch");
            Assert.True(applied.IsSuccess, applied.Error?.Message);
            var reprojected = (await tasks.Repository.FindAsync(id)).Value!;
            Assert.Equal("server-title", reprojected.Title);
            Assert.Equal(plan, reprojected.PlannedDateUtc);

            // 快照重建会清空并重写任务投影；同一任务 id 的本地日期在重建后仍然存在。
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.True((await tasks.SyncStore.MarkPushedAsync(pending.OperationId, 5)).IsSuccess);
            var replaced = await tasks.SyncStore.ReplaceSnapshotAsync([server], "epoch", 9);
            Assert.True(replaced.IsSuccess, replaced.Error?.Message);
            var rebuilt = (await tasks.Repository.FindAsync(id)).Value!;
            Assert.Equal("server-title", rebuilt.Title);
            Assert.Equal(plan, rebuilt.PlannedDateUtc);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Outbox_payload_does_not_carry_planned_date()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var epoch = DateTimeOffset.UnixEpoch;
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            await tasks.Repository.InsertAsync(new(Guid.NewGuid(), "同步任务", "", false, epoch, epoch, 1) { PlannedDateUtc = new DateOnly(2026, 12, 22) });
            var pending = Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            Assert.DoesNotContain("planned", pending.PayloadJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("2026-12-22", pending.PayloadJson, StringComparison.Ordinal);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Migration_008_adds_planned_date_and_keeps_existing_tasks()
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-sync-v2", Guid.NewGuid() + ".sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var id = Guid.NewGuid();
        var epoch = DateTimeOffset.UnixEpoch;
        try
        {
            await using var database = new SqliteModule(new(path), new Diagnostics());
            await database.ActivateAsync();

            // 只应用 001-007：模拟升级前的旧安装。
            var assembly = typeof(TasksSqliteModule).Assembly;
            var resources = assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith("Mosaic.Tasks.Sqlite.Migrations.", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).Take(7).ToArray();
            Assert.Equal(7, resources.Length);
            var migrations = new List<MigrationDefinition>();
            for (var index = 0; index < resources.Length; index++)
            {
                using var stream = assembly.GetManifestResourceStream(resources[index])!;
                using var reader = new StreamReader(stream);
                migrations.Add(new(index + 1, await reader.ReadToEndAsync()));
            }
            var migrated = await database.Session.MigrateAsync(TasksSqliteModule.Definition.Id, migrations);
            Assert.True(migrated.IsSuccess, migrated.Error?.Message);
            var inserted = await database.Session.ExecuteAsync(new(
                "INSERT INTO tasks(id,title,notes,completed,created_at,updated_at,revision) VALUES($id,$title,$notes,0,$created,$updated,1)",
                new Dictionary<string, object?> { ["$id"] = id.ToString("D"), ["$title"] = "旧任务", ["$notes"] = "", ["$created"] = epoch.ToString("O"), ["$updated"] = epoch.ToString("O") }));
            Assert.True(inserted.IsSuccess, inserted.Error?.Message);

            // 完整激活（应用 008）：旧任务保留，新列与索引存在，日期初始为 NULL。
            await using var tasks = new TasksSqliteModule(database.Session);
            await tasks.ActivateAsync();
            var existing = (await tasks.Repository.FindAsync(id)).Value!;
            Assert.Equal("旧任务", existing.Title);
            Assert.Null(existing.PlannedDateUtc);
            var columns = (await database.Session.QueryAsync(new("PRAGMA table_info(tasks)"))).Value;
            Assert.Contains(columns, row => row.String("name") == "planned_date_utc");
            var indexes = (await database.Session.QueryAsync(new("PRAGMA index_list(tasks)"))).Value;
            Assert.Contains(indexes, row => row.String("name") == "ix_tasks_planned_date");
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
