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
        Assert.False((await restore.PrepareAsync(new("bad-not-a-restore-id", new Dictionary<string, object?> { ["no.such.setting"] = 1 }), layout.Core.Api, layout.Core.Validator)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-not-a-restore-id", new Dictionary<string, object?> { ["tasks.title.maxCharacters"] = "not-a-number" }), layout.Core.Api, layout.Core.Validator)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-not-a-restore-id", new Dictionary<string, object?> { ["tasks.title.maxCharacters"] = -1L }), layout.Core.Api, layout.Core.Validator)).IsSuccess);
        Assert.False((await restore.PrepareAsync(new("bad-not-a-restore-id", new Dictionary<string, object?> { ["storage.location"] = "/tmp/db" }), layout.Core.Api, layout.Core.Validator)).IsSuccess);
    }

    [Fact]
    public async Task Restore_accepts_server_snapshot_restore_id()
    {
        await using var layout = await Layout.CreateAsync();
        var operation = new SettingsRestoreOperation("0123456789abcdef0123456789abcdef",
            new Dictionary<string, object?> { ["tasks.confirmDelete"] = false });
        Assert.True((await layout.Restore.PrepareAsync(operation, layout.Core.Api, layout.Core.Validator)).IsSuccess);
    }

    [Fact]
    public async Task Restore_honours_cancellation_and_replay_conflict()
    {
        await using var layout = await Layout.CreateAsync();
        var restore = layout.Restore;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledOperation = new SettingsRestoreOperation("restore-00000000000000000000000000000002-v1", new Dictionary<string, object?> { ["appearance.theme"] = "Dark" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore.PrepareAsync(cancelledOperation, layout.Core.Api, layout.Core.Validator, cancelled.Token));

        var operation = new SettingsRestoreOperation("restore-00000000000000000000000000000001-v1", new Dictionary<string, object?> { ["tasks.confirmDelete"] = false });
        Assert.True((await restore.PrepareAsync(operation, layout.Core.Api, layout.Core.Validator)).IsSuccess);
        var first = await layout.Session.TransactionAsync(transaction =>
            restore.Commit(transaction, operation) is { IsSuccess: true } ? 1 : 0);
        Assert.Equal(1, first.Value);
        var replay = await layout.Session.TransactionAsync(transaction =>
            restore.Commit(transaction, operation) is { IsSuccess: true } ? 1 : 0);
        Assert.Equal(1, replay.Value);
        var different = new SettingsRestoreOperation("restore-00000000000000000000000000000001-v1", new Dictionary<string, object?> { ["tasks.title.maxCharacters"] = 200L });
        var conflict = await restore.PrepareAsync(different, layout.Core.Api, layout.Core.Validator);
        Assert.False(conflict.IsSuccess);
        Assert.Equal(ErrorCodes.Conflict, conflict.Error?.Code);

        var rollback = await layout.Session.TransactionAsync<int>(transaction =>
        {
            var rollbackOperation = new SettingsRestoreOperation("restore-00000000000000000000000000000003-v1", new Dictionary<string, object?> { ["tasks.confirmDelete"] = true });
            Assert.True(restore.PrepareAsync(rollbackOperation, layout.Core.Api, layout.Core.Validator).GetAwaiter().GetResult().IsSuccess);
            Assert.True(restore.Commit(transaction, rollbackOperation).IsSuccess);
            throw new InvalidOperationException("simulated task restore failure");
        });
        Assert.False(rollback.IsSuccess);
        Assert.Equal(false, (await layout.Settings.Repository.LoadAsync()).Value!["tasks.confirmDelete"]);
    }

    private sealed class TestSource : ISettingSource
    {
        public string ModuleId => "test";
        public IReadOnlyList<SettingDefinition> Definitions { get; } =
        [
            new("tasks.confirmDelete", "test", "confirm", "confirm", SettingValueKind.Boolean, false, null, null, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Restart, SettingPersistence.UserSettings),
            new("tasks.title.maxCharacters", "test", "chars", "chars", SettingValueKind.Integer, 100L, 1L, 500L, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Restart, SettingPersistence.UserSettings),
        ];
        public Task<OperationResult> ValidateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct) => Task.FromResult(OperationResult.Success());
        public Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Layout : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "mosaic-restore-" + Guid.NewGuid().ToString("N") + ".sqlite");
        private readonly SqliteModule _storage;
        public SettingsSqliteModule Settings { get; private set; } = null!;
        public SettingsModule Core { get; private set; } = null!;
        public IDatabaseSession Session => _storage.Session;
        public SettingsRestoreTransaction Restore { get; private set; } = null!;

        private Layout() { _storage = new(new(_path), new Diagnostics()); }

        public async Task StartAsync()
        {
            await _storage.ActivateAsync();
            Settings = new(new(_storage.Session));
            await Settings.ActivateAsync();
            Core = new(new SettingsDependencies(Settings.Repository, DeferredSources: [new TestSource()]));
            await Core.ActivateAsync();
            Restore = Settings.CreateRestoreTransaction();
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

internal sealed class SettingsRestoreSource : ISettingSource
{
    public string ModuleId => "restore-test";
    public IReadOnlyList<SettingDefinition> Definitions { get; } =
    [
        new("tasks.confirmDelete", "restore-test", "confirm", "confirm", SettingValueKind.Boolean, false, null, null, null,
            SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Restart, SettingPersistence.UserSettings),
    ];
    public Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct) => Task.CompletedTask;
}
