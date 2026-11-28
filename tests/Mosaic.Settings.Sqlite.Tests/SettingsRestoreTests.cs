using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Core;
using Mosaic.Settings.Sqlite;
using Mosaic.Storage.Contracts;
using Mosaic.Storage.Sqlite;

namespace Mosaic.Settings.Sqlite.Tests;

public sealed class SettingsRestoreTests
{
    private sealed class Diagnostics : IDiagnosticSink { public void Report(string id, Exception error) { } }

    [Fact]
    public async Task Restore_rejects_unknown_keys_wrong_types_and_out_of_range_values()
    {
        await using var layout = await Layout.CreateAsync();
        var restore = layout.Restore;
        Assert.False((await restore.PrepareAsync(new("bad-1", new Dictionary<string, object?> { ["no.such.setting"] = 1 }), layout.Core.Api)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-2", new Dictionary<string, object?> { ["tasks.title.maxCharacters"] = "not-a-number" }), layout.Core.Api)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-3", new Dictionary<string, object?> { ["tasks.title.maxCharacters"] = -1L }), layout.Core.Api)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-4", new Dictionary<string, object?> { ["storage.location"] = "/tmp/db" }), layout.Core.Api)).IsSuccess);
    }

    [Fact]
    public async Task Restore_honours_cancellation_and_replay_conflict()
    {
        await using var layout = await Layout.CreateAsync();
        var restore = layout.Restore;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledOperation = new SettingsRestoreOperation("cancel", new Dictionary<string, object?> { ["appearance.theme"] = "Dark" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore.PrepareAsync(cancelledOperation, layout.Core.Api, cancelled.Token));

        var operation = new SettingsRestoreOperation("restore-1", new Dictionary<string, object?> { ["tasks.confirmDelete"] = false });
        Assert.True((await restore.PrepareAsync(operation, layout.Core.Api)).IsSuccess);
        var first = await layout.Session.TransactionAsync(transaction =>
            restore.Commit(transaction, operation) is { IsSuccess: true } ? 1 : 0);
        Assert.Equal(1, first);
        var replay = await layout.Session.TransactionAsync(transaction =>
            restore.Commit(transaction, operation) is { IsSuccess: true } ? 1 : 0);
        Assert.Equal(1, replay);
        var different = new SettingsRestoreOperation("restore-1", new Dictionary<string, object?> { ["tasks.confirmDelete"] = true });
        Assert.True((await restore.PrepareAsync(different, layout.Core.Api)).IsSuccess);
        var conflict = await layout.Session.TransactionAsync(transaction => restore.Commit(transaction, different));
        Assert.False(conflict.IsSuccess);
        Assert.Equal(ErrorCodes.Conflict, conflict.Error?.Code);

        var rollback = await layout.Session.TransactionAsync(transaction =>
        {
            var rollbackOperation = new SettingsRestoreOperation("rollback", new Dictionary<string, object?> { ["tasks.confirmDelete"] = true });
            Assert.True(restore.PrepareAsync(rollbackOperation, layout.Core.Api).GetAwaiter().GetResult().IsSuccess);
            Assert.True(restore.Commit(transaction, rollbackOperation).IsSuccess);
            throw new InvalidOperationException("simulated task restore failure");
        });
        Assert.False(rollback.IsSuccess);
        Assert.Equal(false, (await layout.Settings.Repository.LoadAsync()).Value!["tasks.confirmDelete"]);
    }

    private sealed class Layout : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "mosaic-restore-" + Guid.NewGuid().ToString("N") + ".sqlite");
        private readonly SqliteModule _storage;
        public SettingsSqliteModule Settings { get; }
        public SettingsModule Core { get; }
        public IDatabaseSession Session => _storage.Session;
        public SettingsRestoreTransaction Restore { get; }

        public Layout()
        {
            _storage = new(new(_path), new Diagnostics());
            Settings = new(new(_storage.Session));
            Core = new(new(Settings.Repository));
            Restore = Settings.CreateRestoreTransaction();
        }

        public async Task StartAsync()
        {
            await _storage.ActivateAsync();
            await Settings.ActivateAsync();
            await Core.ActivateAsync();
        }

        public static async Task<Layout> CreateAsync() { var layout = new Layout(); await layout.StartAsync(); return layout; }
        public async ValueTask DisposeAsync()
        {
            await Core.DisposeAsync();
            await Settings.DisposeAsync();
            await _storage.DisposeAsync();
            File.Delete(_path);
        }
    }
}
