using System.Text.Json;
using Microsoft.Win32;
using Mosaic.Contracts;

namespace Mosaic.Desktop.SmokeTests;

public sealed class StartupRegistrationTests
{
    private sealed class FakeStartup : IWindowsStartupRegistration
    {
        internal FakeStartup(bool enabled = false) => Enabled = enabled;

        internal List<(string Root, bool Enabled)> Calls { get; } = [];
        internal bool Enabled { get; private set; }
        public void SetEnabled(AppPaths paths, bool enabled)
        {
            Enabled = enabled;
            Calls.Add((paths.Root, enabled));
        }
        public bool IsEnabled(AppPaths paths) => Enabled;
    }

    private static AppPaths Paths()
    {
        var root = Path.Combine(Path.GetTempPath(), "Mosaic-startup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Config"));
        File.WriteAllText(Path.Combine(root, "Config", "appsettings.json"), """{"version":1,"modules":[],"providers":{}}""");
        return new(root);
    }

    private static AppConfiguration Configuration(params (string Id, object? Value)[] settings)
    {
        var map = settings.ToDictionary(item => item.Id, item => ToJson(item.Value), StringComparer.Ordinal);
        return new(
            1,
            ["tasks-core"],
            new Dictionary<string, string> { ["tasks.api@1"] = "tasks-core" },
            new StorageConfiguration("sqlite", "local-app-data", "mosaic.sqlite"))
        {
            Settings = map
        };
    }

    private static JsonElement ToJson<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static string TestKeyRoot() => @"Software\Mosaic.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Persist_writes_config_then_registers_startup_with_workspace_root()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup();
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", false)), startup);
            var result = await source.PersistAsync(new Dictionary<string, object?> { ["startup.runAtLogon"] = true });
            Assert.True(result.IsSuccess);
            var call = Assert.Single(startup.Calls);
            Assert.Equal(paths.Root, call.Root);
            Assert.True(call.Enabled);
            Assert.Equal(true, source.GetValue("startup.runAtLogon"));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public async Task Rollback_restores_previous_startup_state()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup();
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", false)), startup);
            await source.PersistAsync(new Dictionary<string, object?> { ["startup.runAtLogon"] = true });
            var rollback = await source.RollbackAsync();
            Assert.True(rollback.IsSuccess);
            Assert.Equal([true, false], startup.Calls.Select(c => c.Enabled).ToArray());
            Assert.Equal(false, source.GetValue("startup.runAtLogon"));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Reconcile_registers_missing_entry_when_persisted_true()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup(enabled: false);
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", true)), startup);
            source.ReconcileStartupRegistration();
            var call = Assert.Single(startup.Calls);
            Assert.Equal(paths.Root, call.Root);
            Assert.True(call.Enabled);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Reconcile_leaves_matching_entry_untouched_when_persisted_true()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup(enabled: true);
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", true)), startup);
            source.ReconcileStartupRegistration();
            Assert.Empty(startup.Calls);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Reconcile_removes_owned_entry_when_persisted_false()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup(enabled: true);
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", false)), startup);
            source.ReconcileStartupRegistration();
            var call = Assert.Single(startup.Calls);
            Assert.False(call.Enabled);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Reconcile_treats_absent_setting_as_disabled()
    {
        var paths = Paths();
        try
        {
            var startup = new FakeStartup(enabled: true);
            var source = new HostSettingSource(paths, Configuration(), startup);
            source.ReconcileStartupRegistration();
            var call = Assert.Single(startup.Calls);
            Assert.False(call.Enabled);
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Startup_command_quotes_paths_and_binds_nondefault_data_root()
    {
        var paths = Paths();
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
            Assert.Equal(
                "\"" + exe + "\" --data-root \"" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root)) + "\"",
                WindowsStartupRegistration.CommandFor(paths));
            var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mosaic");
            Assert.Equal("\"" + exe + "\"", WindowsStartupRegistration.CommandFor(new(defaultRoot)));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Enabled_match_is_exact_against_command_for_this_workspace()
    {
        var paths = Paths();
        try
        {
            var command = WindowsStartupRegistration.CommandFor(paths);
            Assert.True(WindowsStartupRegistration.MatchesCommand(paths, command));
            Assert.False(WindowsStartupRegistration.MatchesCommand(paths, command + " --extra"));
            Assert.False(WindowsStartupRegistration.MatchesCommand(paths, null));
            var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mosaic");
            Assert.False(WindowsStartupRegistration.MatchesCommand(new(defaultRoot), command));
        }
        finally { Directory.Delete(paths.Root, true); }
    }

    [Fact]
    public void Reconcile_disabled_with_clean_registry_creates_no_keys()
    {
        var paths = Paths();
        var keyRoot = TestKeyRoot();
        try
        {
            var registration = new WindowsStartupRegistration(
                keyRoot + @"\Run", "Mosaic.Test", keyRoot + @"\Startup", "DataRoot");
            var source = new HostSettingSource(paths, Configuration(("startup.runAtLogon", false)), registration);
            source.ReconcileStartupRegistration();
            Assert.Null(Registry.CurrentUser.OpenSubKey(keyRoot));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyRoot, throwOnMissingSubKey: false);
            Directory.Delete(paths.Root, true);
        }
    }

    [Fact]
    public void SetEnabled_round_trip_uses_isolated_keys_and_clears_ownership()
    {
        var paths = Paths();
        var keyRoot = TestKeyRoot();
        try
        {
            var registration = new WindowsStartupRegistration(
                keyRoot + @"\Run", "Mosaic.Test", keyRoot + @"\Startup", "DataRoot");
            registration.SetEnabled(paths, true);
            Assert.True(registration.IsEnabled(paths));
            using (var run = Registry.CurrentUser.OpenSubKey(keyRoot + @"\Run"))
                Assert.Equal(WindowsStartupRegistration.CommandFor(paths), run!.GetValue("Mosaic.Test") as string);
            using (var ownership = Registry.CurrentUser.OpenSubKey(keyRoot + @"\Startup"))
                Assert.Equal(Path.GetFullPath(paths.Root), ownership!.GetValue("DataRoot") as string);

            registration.SetEnabled(paths, false);
            Assert.False(registration.IsEnabled(paths));
            using (var ownership = Registry.CurrentUser.OpenSubKey(keyRoot + @"\Startup"))
                Assert.Null(ownership?.GetValue("DataRoot"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyRoot, throwOnMissingSubKey: false);
            Directory.Delete(paths.Root, true);
        }
    }
}
