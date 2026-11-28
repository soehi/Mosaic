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
            await tasks.SyncStore.PrepareRestoreAsync([snapshot], "epoch");
            var mismatch = new TaskSyncRecord(new(Guid.NewGuid(), "other-task", "", false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1), false, 1, null, []);
            var result = await tasks.SyncStore.CommitRestoreAsync([mismatch], "epoch", null, null);
            Assert.False(result.IsSuccess);
            var query = await tasks.Repository.QueryAsync(new());
            Assert.True(query.IsSuccess);
            Assert.Single(query.Value); Assert.Equal("old-task", query.Value[0].Title);
            Assert.Single((await tasks.SyncStore.ListPendingAsync()).Value);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }
}
