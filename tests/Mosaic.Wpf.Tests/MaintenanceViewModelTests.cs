using Mosaic.Contracts;
using Mosaic.Maintenance.Contracts;
using Mosaic.Maintenance.Wpf.Internal;
using Mosaic.Presentation.Wpf;
using Mosaic.Presentation.Contracts;
using Mosaic.Storage.Contracts;
using System.IO;
using System.Reflection;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class MaintenanceViewModelTests
{
    private static readonly StorageRelocationPlan Plan = new(
        @"C:\data\mosaic.sqlite", @"D:\moved", @"D:\moved\mosaic.sqlite", 4096, true);

    [Fact]
    public async Task Initialize_shows_storage_and_install_information()
    {
        var relocation = new FakeRelocation { Location = new(@"C:\data", @"C:\data\mosaic.sqlite", 4096) };
        var maintenance = new FakeMaintenance { Info = Installed("0.16.6", @"C:\Program Files\Mosaic") };
        var viewModel = Create(relocation, maintenance);

        await viewModel.InitializeAsync();

        Assert.Equal(@"C:\data", viewModel.CurrentLocation);
        Assert.Equal(@"C:\data\mosaic.sqlite", viewModel.CurrentDatabase);
        Assert.Equal("4.0 KB", viewModel.DatabaseSize);
        Assert.Equal(@"C:\data", viewModel.TargetFolder);
        Assert.True(viewModel.IsInstalled);
        Assert.Contains("0.16.6", viewModel.InstallSummary);
        Assert.True(viewModel.UninstallCommand.CanExecute(null));
        Assert.True(viewModel.RepairCommand.CanExecute(null));
    }

    [Fact]
    public async Task Portable_install_disables_uninstall_and_repair()
    {
        var maintenance = new FakeMaintenance { Info = new(MaintenanceAvailability.Portable, null, null, null, @"C:\data") };
        var viewModel = Create(new FakeRelocation(), maintenance);

        await viewModel.InitializeAsync();

        Assert.False(viewModel.IsInstalled);
        Assert.False(viewModel.UninstallCommand.CanExecute(null));
        Assert.False(viewModel.RepairCommand.CanExecute(null));
    }

    [Fact]
    public async Task Pending_relocation_result_is_shown_once()
    {
        var relocation = new FakeRelocation
        {
            Outcome = new(false, "目标磁盘可用空间不足。", null, DateTimeOffset.Now)
        };
        var viewModel = Create(relocation, new FakeMaintenance());

        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasStatus);
        Assert.Contains("目标磁盘可用空间不足。", viewModel.StatusMessage);
        Assert.Null(await relocation.ReadResultAsync());
    }

    [Fact]
    public async Task Migrate_reports_plan_failure_without_asking_for_confirmation()
    {
        var relocation = new FakeRelocation
        {
            PlanResult = OperationResult<StorageRelocationPlan>.Failure(
                new(ErrorCodes.InvalidRequest, "目标文件夹不存在，请先创建。", "target"))
        };
        var dialogs = new FakeDialogs();
        var viewModel = Create(relocation, new FakeMaintenance(), dialogs: dialogs);

        await viewModel.MigrateCommand.ExecuteAsync(null);

        Assert.False(dialogs.Confirmed);
        Assert.Null(relocation.Scheduled);
        Assert.Equal("目标文件夹不存在，请先创建。", viewModel.StatusMessage);
    }

    [Fact]
    public async Task Migrate_schedules_after_confirmation_and_requests_restart()
    {
        var relocation = new FakeRelocation();
        var dialogs = new FakeDialogs();
        var lifecycle = new FakeLifecycle();
        var viewModel = Create(relocation, new FakeMaintenance(), lifecycle: lifecycle, dialogs: dialogs);
        viewModel.TargetFolder = @"D:\moved";

        await viewModel.MigrateCommand.ExecuteAsync(null);

        Assert.True(dialogs.Confirmed);
        Assert.Equal(Plan, relocation.Scheduled);
        Assert.Equal(@"D:\moved", relocation.Requested!.TargetDirectory);
        Assert.True(relocation.Requested.KeepSource);
        Assert.Equal(1, lifecycle.Restarts);
        Assert.True(viewModel.HasStatus);
    }

    [Fact]
    public async Task Migrate_stops_when_the_user_declines()
    {
        var relocation = new FakeRelocation();
        var dialogs = new FakeDialogs { ConfirmResult = false };
        var lifecycle = new FakeLifecycle();
        var viewModel = Create(relocation, new FakeMaintenance(), lifecycle: lifecycle, dialogs: dialogs);

        await viewModel.MigrateCommand.ExecuteAsync(null);

        Assert.Null(relocation.Scheduled);
        Assert.Equal(0, lifecycle.Restarts);
        Assert.False(viewModel.HasStatus);
    }

    [Fact]
    public async Task Uninstall_needs_a_second_confirmation_before_deleting_data()
    {
        var relocation = new FakeRelocation();
        var maintenance = new FakeMaintenance { Info = Installed("0.16.6", @"C:\Program Files\Mosaic") };
        var dialogs = new FakeDialogs();
        dialogs.ConfirmResults.Enqueue(true);   // 第一次：确认卸载
        dialogs.ConfirmResults.Enqueue(false);  // 第二次：取消「永久删除本机数据」
        var viewModel = Create(relocation, maintenance, dialogs: dialogs);
        await viewModel.InitializeAsync();
        viewModel.DeleteUserData = true;

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.Equal(2, dialogs.ConfirmCalls.Count);
        Assert.Null(maintenance.UninstallRequest);
    }

    [Fact]
    public async Task Uninstall_delete_confirmation_states_permanent_data_loss()
    {
        var maintenance = new FakeMaintenance { Info = Installed("0.16.6", @"C:\Program Files\Mosaic") };
        var dialogs = new FakeDialogs();
        dialogs.ConfirmResults.Enqueue(true);   // 第一次：确认卸载
        dialogs.ConfirmResults.Enqueue(true);   // 第二次：确认永久删除数据
        var viewModel = Create(new FakeRelocation(), maintenance, dialogs: dialogs);
        await viewModel.InitializeAsync();
        viewModel.DeleteUserData = true;

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.Equal(2, dialogs.ConfirmCalls.Count);
        var deletePrompt = dialogs.ConfirmCalls[1];
        Assert.Contains("永久删除", deletePrompt.Message, StringComparison.Ordinal);
        Assert.Contains("本机任务", deletePrompt.Message, StringComparison.Ordinal);
        Assert.Contains("设置与附件", deletePrompt.Message, StringComparison.Ordinal);
        Assert.Contains("无法恢复", deletePrompt.Message, StringComparison.Ordinal);
        // 删除分支的第一次确认不能是「数据会保留」的文案。
        Assert.DoesNotContain("会保留", dialogs.ConfirmCalls[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uninstall_keeps_data_by_default_and_requests_exit()
    {
        var maintenance = new FakeMaintenance { Info = Installed("0.16.6", @"C:\Program Files\Mosaic") };
        var dialogs = new FakeDialogs();
        var lifecycle = new FakeLifecycle();
        var viewModel = Create(new FakeRelocation(), maintenance, lifecycle: lifecycle, dialogs: dialogs);
        await viewModel.InitializeAsync();

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.False(dialogs.DeleteConfirmed);
        Assert.False(maintenance.UninstallRequest!.DeleteUserData);
        Assert.Equal(1, lifecycle.Exits);
        Assert.True(viewModel.HasStatus);
    }

    [Fact]
    public async Task Uninstall_cancels_the_helper_when_exit_is_refused()
    {
        var maintenance = new FakeMaintenance { Info = Installed("0.16.6", @"C:\Program Files\Mosaic") };
        var lifecycle = new FakeLifecycle { ExitResult = OperationResult.Failure(new(ErrorCodes.Canceled, "退出已取消，操作未执行。")) };
        var viewModel = Create(new FakeRelocation(), maintenance, lifecycle: lifecycle);
        await viewModel.InitializeAsync();

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.NotNull(maintenance.UninstallRequest);
        Assert.Equal(1, maintenance.CancelCalls);
        Assert.Equal("退出已取消，操作未执行。", viewModel.StatusMessage);
    }

    [Fact]
    public async Task Uninstall_failure_result_is_shown_and_reported_to_diagnostics()
    {
        var maintenance = new FakeMaintenance
        {
            Info = Installed("0.16.6", @"C:\Program Files\Mosaic"),
            PrepareUninstallResult = OperationResult.Failure(
                new(ErrorCodes.InternalError, "维护助手启动后立即退出（退出码 1），操作未开始。"))
        };
        var dialogs = new FakeDialogs();
        dialogs.ConfirmResults.Enqueue(true);
        var diagnostics = new FakeDiagnostics();
        var viewModel = Create(new FakeRelocation(), maintenance, dialogs: dialogs, diagnostics: diagnostics);
        await viewModel.InitializeAsync();

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasStatus);
        Assert.Equal("维护助手启动后立即退出（退出码 1），操作未开始。", viewModel.StatusMessage);
        Assert.Contains(diagnostics.Reports, report =>
            report.Exception.Message.Contains("维护助手启动后立即退出", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uninstall_exception_from_helper_is_shown_and_reported_to_diagnostics()
    {
        var maintenance = new FakeMaintenance
        {
            Info = Installed("0.16.6", @"C:\Program Files\Mosaic"),
            PrepareUninstallError = new InvalidOperationException("无法启动维护助手进程。")
        };
        var dialogs = new FakeDialogs();
        dialogs.ConfirmResults.Enqueue(true);
        var diagnostics = new FakeDiagnostics();
        var viewModel = Create(new FakeRelocation(), maintenance, dialogs: dialogs, diagnostics: diagnostics);
        await viewModel.InitializeAsync();

        await viewModel.UninstallCommand.ExecuteAsync(null);

        Assert.Equal("无法启动维护助手进程。", viewModel.StatusMessage);
        Assert.Contains(diagnostics.Reports, report => report.CorrelationId == "maintenance.uninstall");
    }

    [Fact]
    public void Uninstall_data_targets_include_the_relocated_database_and_attachments()
    {
        var serviceType = WindowsMaintenanceServiceType();
        var container = Path.Combine(Path.GetTempPath(), "mosaic-uninstall-" + Guid.NewGuid().ToString("N"));
        var dataRoot = Path.Combine(container, "root");
        var relocated = Path.Combine(container, "moved");
        var untouched = Path.Combine(container, "default");
        try
        {
            Directory.CreateDirectory(Path.Combine(dataRoot, "Config"));
            Directory.CreateDirectory(Path.Combine(dataRoot, "Attachments"));
            Directory.CreateDirectory(Path.Combine(dataRoot, "Data"));
            Directory.CreateDirectory(relocated);
            Directory.CreateDirectory(untouched);
            var jsonLocation = relocated.Replace("\\", "\\\\", StringComparison.Ordinal);
            File.WriteAllText(
                Path.Combine(dataRoot, "Config", "appsettings.json"),
                "{\"settings\":{\"storage.location\":\"" + jsonLocation + "\",\"storage.filename\":\"mosaic.sqlite\"}}");
            File.WriteAllText(Path.Combine(dataRoot, "Data", "mosaic.sqlite"), "source-copy");
            File.WriteAllText(Path.Combine(dataRoot, "Attachments", "note.txt"), "attachment");
            File.WriteAllText(Path.Combine(relocated, "mosaic.sqlite"), "relocated-db");
            File.WriteAllText(Path.Combine(relocated, "mosaic.sqlite-wal"), "wal");
            File.WriteAllText(Path.Combine(untouched, "keep.txt"), "keep");

            var targets = ((IEnumerable<string>)InvokeStatic(
                serviceType, "CollectUninstallDataTargets", new object?[] { new[] { dataRoot } })!).ToArray();
            var failures = ((IEnumerable<string>)InvokeStatic(
                serviceType, "DeleteUninstallData", new object?[] { targets })!).ToArray();

            Assert.Empty(failures);
            Assert.False(Directory.Exists(dataRoot));
            Assert.False(File.Exists(Path.Combine(dataRoot, "Attachments", "note.txt")));
            Assert.False(File.Exists(Path.Combine(relocated, "mosaic.sqlite")));
            Assert.False(File.Exists(Path.Combine(relocated, "mosaic.sqlite-wal")));
            Assert.True(File.Exists(Path.Combine(untouched, "keep.txt")));
        }
        finally
        {
            if (Directory.Exists(container)) Directory.Delete(container, recursive: true);
        }
    }

    [Fact]
    public void Data_root_resolution_prefers_the_recorded_installer_root()
    {
        var serviceType = WindowsMaintenanceServiceType();
        var defaultRoot = (string)InvokeStatic(serviceType, "DefaultDataRoot", Array.Empty<object?>())!;
        const string recorded = @"D:\MosaicData";
        var resolved = (string)InvokeStatic(serviceType, "ResolveDataRoot", new object?[] { recorded, defaultRoot })!;
        var fallback = (string)InvokeStatic(serviceType, "ResolveDataRoot", new object?[] { null, defaultRoot })!;

        Assert.Equal(recorded, resolved);
        Assert.NotEqual(defaultRoot, resolved);
        Assert.Equal(Path.TrimEndingDirectorySeparator(defaultRoot), fallback);
    }

    [Fact]
    public void Recorded_custom_root_is_deletable_but_an_unrecorded_one_is_refused()
    {
        var serviceType = WindowsMaintenanceServiceType();
        var custom = Path.Combine(Path.GetTempPath(), "mosaic-recorded-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(custom);
            Assert.True((bool)InvokeStatic(serviceType, "IsAllowedDeleteRoot", new object?[] { custom, custom })!);
            Assert.False((bool)InvokeStatic(serviceType, "IsAllowedDeleteRoot", new object?[] { custom, @"D:\OtherRoot" })!);
        }
        finally
        {
            if (Directory.Exists(custom)) Directory.Delete(custom, recursive: true);
        }
    }

    [Fact]
    public Task View_loads_with_theme_resources_and_bindings() => Sta.Run(() =>
    {
        var view = ThemedView();
        view.Measure(new System.Windows.Size(900, 700));
        view.Arrange(new System.Windows.Rect(0, 0, 900, 700));
        Assert.NotNull(view.Content);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Browse_button_moves_below_the_path_when_the_view_is_narrow() => Sta.Run(() =>
    {
        var view = ThemedView();
        var button = Assert.IsType<System.Windows.Controls.Button>(view.FindName("BrowseButton"));

        view.Measure(new System.Windows.Size(560, 700));
        view.Arrange(new System.Windows.Rect(0, 0, 560, 700));
        view.UpdateLayout();
        Assert.Equal(1, System.Windows.Controls.Grid.GetRow(button));
        Assert.Equal(0, System.Windows.Controls.Grid.GetColumn(button));

        view.Measure(new System.Windows.Size(900, 700));
        view.Arrange(new System.Windows.Rect(0, 0, 900, 700));
        view.UpdateLayout();
        Assert.Equal(0, System.Windows.Controls.Grid.GetRow(button));
        Assert.Equal(1, System.Windows.Controls.Grid.GetColumn(button));
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(MosaicThemeVariant.Light, false)]
    [InlineData(MosaicThemeVariant.Dark, true)]
    [InlineData(MosaicThemeVariant.HighContrast, true)]
    public Task Maintenance_storage_controls_fit_compact_width(MosaicThemeVariant variant, bool english) => Sta.Run(async () =>
    {
        var view = ThemedView();
        view.Resources.MergedDictionaries.Add(MaintenanceLocalizationDictionaries.Dictionary(english));
        MosaicThemeManager.Apply(view.Resources, variant);
        var model = Assert.IsType<MaintenanceViewModel>(view.DataContext);
        await model.InitializeAsync();
        const int width = 560, height = 680;
        view.Measure(new System.Windows.Size(width, height));
        view.Arrange(new System.Windows.Rect(0, 0, width, height));
        view.UpdateLayout();
        var browse = Assert.IsType<System.Windows.Controls.Button>(view.FindName("BrowseButton"));
        Assert.NotNull(browse.Content);
        Assert.Equal(1, System.Windows.Controls.Grid.GetRow(browse));
        Assert.InRange(browse.TranslatePoint(new System.Windows.Point(browse.ActualWidth, 0), view).X, 1, width);
        PreviewCaptureTests.Render(view, width, height, System.IO.Path.Combine(PreviewCaptureTests.EvidenceDirectory(),
            $"maintenance-{variant.ToString().ToLowerInvariant()}.png"));
    });

    private static Mosaic.Maintenance.Wpf.Views.MaintenanceView ThemedView()
    {
        // MaintenanceView resolves {StaticResource MosaicTheme.GroupSurfaceKey} while its BAML is
        // parsed, so Application.Resources must already hold Theme.xaml (same requirement as AccountView).
        UiTestApplication.EnsureTheme();
        var view = new Mosaic.Maintenance.Wpf.Views.MaintenanceView
        {
            DataContext = Create(new FakeRelocation(), new FakeMaintenance())
        };
        view.Resources.MergedDictionaries.Add(Assert.IsType<System.Windows.ResourceDictionary>(
            System.Windows.Application.LoadComponent(
                new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative))));
        Mosaic.Presentation.Wpf.MosaicThemeManager.Apply(view.Resources, Mosaic.Presentation.Wpf.MosaicThemeVariant.Dark);
        return view;
    }

    private static MaintenanceViewModel Create(
        FakeRelocation relocation,
        FakeMaintenance maintenance,
        FakeLifecycle? lifecycle = null,
        FakeDialogs? dialogs = null,
        FakeDiagnostics? diagnostics = null) =>
        new(relocation, maintenance, lifecycle ?? new FakeLifecycle(), dialogs ?? new FakeDialogs(), diagnostics ?? new FakeDiagnostics());

    private static MaintenanceInfo Installed(string version, string location) =>
        new(MaintenanceAvailability.Installed, "{4D2B073C-72D5-4C3A-B845-65FC2C52D23C}", location, version, @"C:\data");

    // B/C 的实现在 Mosaic.Maintenance.Windows 中；本测试工程不引用它，因此按需从构建输出反射加载，
    // 直接验证生产代码而非复制一份实现。运行前需先构建该工程（Release/Debug 与测试配置一致）。
    private static Type WindowsMaintenanceServiceType()
    {
        var root = FindRepoRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var dll = root is null
            ? null
            : Path.Combine(
                root, "src", "Modules", "Maintenance", "Mosaic.Maintenance.Windows",
                "bin", configuration, "net10.0-windows", "Mosaic.Maintenance.Windows.dll");
        Assert.SkipUnless(
            dll is not null && File.Exists(dll),
            $"未找到 {configuration} 配置的 Mosaic.Maintenance.Windows.dll；请先构建 Mosaic.Maintenance.Windows 再运行本用例。");
        var assembly = Assembly.LoadFrom(dll!);
        return assembly.GetType("Mosaic.Maintenance.Windows.WindowsMaintenanceService")
            ?? throw new InvalidOperationException("构建产物中未找到 WindowsMaintenanceService 类型。");
    }

    private static object? InvokeStatic(Type type, string method, object?[] arguments)
    {
        var info = type.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"未在 {type.FullName} 找到方法 {method}。");
        return info.Invoke(null, arguments);
    }

    private static string? FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaic.sln"))) return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }

    private sealed class FakeRelocation : IStorageRelocation
    {
        public StorageLocationInfo Location { get; set; } = new(@"C:\data", @"C:\data\mosaic.sqlite", 0);
        public OperationResult<StorageRelocationPlan> PlanResult { get; set; } = OperationResult<StorageRelocationPlan>.Success(Plan);
        public StorageRelocationResult? Outcome { get; set; }
        public StorageRelocationRequest? Requested { get; private set; }
        public StorageRelocationPlan? Scheduled { get; private set; }

        public Task<OperationResult<StorageLocationInfo>> GetLocationAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<StorageLocationInfo>.Success(Location));

        public Task<OperationResult<StorageRelocationPlan>> PlanAsync(StorageRelocationRequest request, CancellationToken cancellationToken = default)
        {
            Requested = request;
            return Task.FromResult(PlanResult);
        }

        public Task<OperationResult> ScheduleAsync(StorageRelocationPlan plan, CancellationToken cancellationToken = default)
        {
            Scheduled = plan;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<StorageRelocationResult?> ReadResultAsync(CancellationToken cancellationToken = default)
        {
            var outcome = Outcome;
            Outcome = null;
            return Task.FromResult(outcome);
        }
    }

    private sealed class FakeMaintenance : IMaintenanceService
    {
        public MaintenanceInfo Info { get; set; } = new(MaintenanceAvailability.Portable, null, null, null, @"C:\data");
        public UninstallRequest? UninstallRequest { get; private set; }
        public int CancelCalls { get; private set; }
        public OperationResult PrepareUninstallResult { get; set; } = OperationResult.Success();
        public Exception? PrepareUninstallError { get; set; }

        public Task<OperationResult<MaintenanceInfo>> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<MaintenanceInfo>.Success(Info));

        public Task<OperationResult> PrepareUninstallAsync(UninstallRequest request, CancellationToken cancellationToken = default)
        {
            UninstallRequest = request;
            if (PrepareUninstallError is not null) throw PrepareUninstallError;
            return Task.FromResult(PrepareUninstallResult);
        }

        public Task<OperationResult> PrepareRepairAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult> CancelPendingAsync(CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.FromResult(OperationResult.Success());
        }
    }

    private sealed class FakeLifecycle : IApplicationLifecycle
    {
        public OperationResult ExitResult { get; set; } = OperationResult.Success();
        public OperationResult RestartResult { get; set; } = OperationResult.Success();
        public int Exits { get; private set; }
        public int Restarts { get; private set; }

        public Task<OperationResult> RequestExitAsync(CancellationToken cancellationToken = default)
        {
            Exits++;
            return Task.FromResult(ExitResult);
        }

        public Task<OperationResult> RequestRestartAsync(CancellationToken cancellationToken = default)
        {
            Restarts++;
            return Task.FromResult(RestartResult);
        }
    }

    private sealed class FakeDialogs : IUserDialogService
    {
        public bool ConfirmResult { get; set; } = true;
        public bool DeleteConfirmResult { get; set; } = true;
        public Queue<bool> ConfirmResults { get; } = new();
        public List<(string Title, string Message)> ConfirmCalls { get; } = new();
        public bool Confirmed => ConfirmCalls.Count > 0;
        public bool DeleteConfirmed { get; private set; }

        public Task<bool> ConfirmDeleteAsync(string title)
        {
            DeleteConfirmed = true;
            return Task.FromResult(DeleteConfirmResult);
        }

        public Task<bool> ConfirmAsync(string title, string message)
        {
            ConfirmCalls.Add((title, message));
            return Task.FromResult(ConfirmResults.Count > 0 ? ConfirmResults.Dequeue() : ConfirmResult);
        }

        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);

        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class FakeDiagnostics : IDiagnosticSink
    {
        public List<(string CorrelationId, Exception Exception)> Reports { get; } = new();

        public void Report(string correlationId, Exception exception) => Reports.Add((correlationId, exception));
    }
}
