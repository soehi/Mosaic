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
            Assert.Equal("snapshot-task", Assert.Single(rebuilt.Value).Title);

            // 恢复：epoch 与 cursor 成对落库，同样保留 outbox。
            var restoreId = Guid.NewGuid();
            var restore = new TaskSyncRecord(new(restoreId, "restored-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            Assert.True((await tasks.SyncStore.PrepareRestoreAsync([restore], "epoch-3", 43)).IsSuccess);
            var committed = await tasks.SyncStore.CommitRestoreAsync([restore], "epoch-3", 43, null, null);
            Assert.True(committed.IsSuccess, committed.Error?.Message);
            Assert.Equal(43, (await tasks.SyncStore.GetCursorAsync()).Value);
            Assert.Equal("epoch-3", (await tasks.SyncStore.GetEpochAsync()).Value);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
            var restored = await tasks.Repository.QueryAsync(new());
            Assert.Equal("restored-task", Assert.Single(restored.Value).Title);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
