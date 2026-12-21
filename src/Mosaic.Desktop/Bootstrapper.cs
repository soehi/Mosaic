using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mosaic.Contracts;
using Mosaic.Kernel;
using Mosaic.Presentation.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Shell.Wpf;
using Mosaic.DesktopPresence.Contracts;
using Mosaic.Maintenance.Contracts;
using Mosaic.Auth.Contracts;
using Mosaic.Desktop.Mcp;

namespace Mosaic.Desktop;

internal sealed class Bootstrapper : IAsyncDisposable
{
    private readonly ModuleRuntime _runtime = new();
    private readonly ContributionRegistry _contributions = new();
    private readonly Dictionary<IModuleActivation, IDisposable> _uiRegistrations = [];
    private IDisposable? _shellSettingsRegistration;
    private ISettingsCore? _settingsCore;
    private SyncConnectionStatusSource? _connectionStatus;
    private IHost? _host;
    private bool _disposed;
    internal Mosaic.FloatingWindows.Wpf.FloatingWindowsModule? Floating {get;private set;}
    internal IDesktopPresenceApi? Presence { get; private set; }
    internal IAuthApi? Auth { get; private set; }
    internal TaskMcpServer? Mcp { get; private set; }
    internal Bootstrapper()
    {
        _runtime.ModuleStarted += OnModuleStarted;
        _runtime.ModuleStopping += OnModuleStopping;
    }
    internal async Task<ShellWindow> StartAsync(AppPaths paths, IUiDispatcher dispatcher, IUserDialogService dialogs, IDesktopWindowHost windowHost, bool? configurationExistedAtStartup = null, IApplicationLifecycle? lifecycle = null)
    {
        var configurationExisted = configurationExistedAtStartup ?? File.Exists(paths.ConfigPath);
        var configuration = AppConfiguration.Load(paths);
        var (host, hostSettings, storage, ordered) = await StartCoreAsync(paths, configuration, new WindowsStartupRegistration());
        _host = host;
        var diagnostics = host.Services.GetRequiredService<IDiagnosticSink>();
        var context = new ModuleRuntimeContext(
            paths,
            storage,
            _host.Services.GetRequiredService<TimeProvider>(),
            _host.Services.GetRequiredService<IIdGenerator>(),
            diagnostics,
            dispatcher,
            dialogs)
        {
            HostSettings = hostSettings,
            ConfigurationExisted = configurationExisted,
            WindowHost = windowHost,
            Lifecycle = lifecycle,
            McpServerAccessor = () => Mcp
        };
        try
        {
            await _runtime.StartAsync(ordered, manifest => BuiltInModuleCatalog.Create(context, manifest), CancellationToken.None);
            Presence = context.Presence;
            Floating=context.Floating;
            Auth = context.Auth?.Api;
            Mcp = StartMcp(hostSettings, context.Tasks, diagnostics);
            _connectionStatus = context.ConnectionStatus;
            if (context.ReleaseSummary is { } summary) await summary.RequestStartupReadyAsync();
            if (Floating is {} floating) await floating.RestoreAsync();
            var settingsApi = context.Settings?.Api;
            _settingsCore = settingsApi;
            _shellSettingsRegistration = settingsApi?.Register(new ShellSettingSource());
            return new ShellWindow(_contributions, dialogs, settingsApi, context.SettingsPages);
        }
        catch (Exception)
        {
            try { await DisposeAsync(); }
            catch (Exception cleanupError)
            {
                var correlationId = Guid.NewGuid().ToString("N");
                try { diagnostics.Report(correlationId, cleanupError); } catch { }
            }
            throw;
        }
    }
    /// <summary>
    /// StartAsync 的前半段：配置校验、宿主建立与启动、登录项对账。抽成静态入口是为了让测试
    /// 能执行与 StartAsync 完全相同的对账代码，而不是复制一段只在测试里运行的调用。
    /// </summary>
    internal static async Task<(IHost Host, HostSettingSource Settings, StorageConfiguration Storage, IReadOnlyList<ModuleManifest> Ordered)> StartCoreAsync(
        AppPaths paths, AppConfiguration configuration, IWindowsStartupRegistration startup)
    {
        var hostSettings = new HostSettingSource(paths, configuration, startup);
        await StartupStorageRelocation.RunAsync(paths, configuration, hostSettings);
        var storage = new StorageConfiguration(
            "sqlite",
            hostSettings.GetValue("storage.location") as string ?? configuration.Storage.Location,
            hostSettings.GetValue("storage.filename") as string ?? configuration.Storage.Filename);
        if (storage.Location != "local-app-data" && !Path.IsPathFullyQualified(storage.Location))
            throw new ConfigurationException("存储位置必须是 local-app-data 或绝对路径。");
        if (!AppConfiguration.IsValidDatabaseFilename(storage.Filename))
            throw new ConfigurationException("存储配置无效，数据库名称必须是合法的单个文件名。");
        var configuredModules = hostSettings.GetValue("host.modules") as string[] ?? configuration.Modules;
        var configuredProviders = hostSettings.GetValue("host.providers") as IReadOnlyDictionary<string, string> ?? configuration.Providers;
        var semantic = await hostSettings.ValidateAsync(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["host.modules"] = configuredModules,
            ["host.providers"] = configuredProviders
        });
        if (!semantic.IsSuccess) throw new ConfigurationException("模块或能力绑定配置无效：" + semantic.Error!.Message);
        IReadOnlyList<ModuleManifest> ordered;
        try { ordered = ModuleGraph.Resolve(configuredModules.Select(id => BuiltInModuleCatalog.Definitions[id]).ToArray(), configuredProviders); }
        catch (InvalidOperationException ex) { throw new ConfigurationException("模块依赖校验失败：" + ex.Message); }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new FileLoggerProvider(paths.Logs, ResolveLogLevel(hostSettings), ResolveLogRetention(hostSettings)));
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<IIdGenerator, IdGenerator>();
        builder.Services.AddSingleton<IDiagnosticSink, DiagnosticSink>();
        var host = builder.Build();
        await host.StartAsync();
        var diagnostics = host.Services.GetRequiredService<IDiagnosticSink>();
        await ReconcileStartupAsync(paths, configuration, startup, diagnostics);
        return (host, hostSettings, storage, ordered);
    }

    /// <summary>
    /// 按持久化的 startup.runAtLogon 对账注册表登录项；失败只记诊断，不阻止应用启动。
    /// StartCoreAsync 在启动路径上调用它，回归测试也调用同一实现。
    /// </summary>
    internal static Task ReconcileStartupAsync(
        AppPaths paths, AppConfiguration configuration, IWindowsStartupRegistration startup, IDiagnosticSink diagnostics)
    {
        try { new HostSettingSource(paths, configuration, startup).ReconcileStartupRegistration(); }
        catch (Exception exception)
        {
            // 登录项对账失败不应阻止应用启动；记录后继续，用户下次保存设置时会再次尝试。
            var correlationId = Guid.NewGuid().ToString("N");
            try { diagnostics.Report(correlationId, exception); } catch { }
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_settingsCore is not null && _shellSettingsRegistration is not null)
        {
            var ready = await _settingsCore.PrepareSourceStopAsync("shell");
            if (!ready.IsSuccess) throw new InvalidOperationException(ready.Error!.Message);
        }
        _shellSettingsRegistration?.Dispose();
        _shellSettingsRegistration = null;
        foreach (var registration in _uiRegistrations.Values) registration.Dispose();
        _uiRegistrations.Clear();
        _contributions.Clear();
        _connectionStatus?.Dispose();
        _connectionStatus = null;
        if (Mcp is { } mcp)
        {
            Mcp = null;
            try { await mcp.DisposeAsync(); }
            catch { }
        }
        try { await _runtime.DisposeAsync(); }
        finally
        {
            if (_host is not null)
            {
                try { await _host.StopAsync(); }
                finally { _host.Dispose(); }
            }
        }
    }
    private void OnModuleStarted(IModuleActivation module)
    {
        if (module is IUiModule ui) _uiRegistrations[module] = _contributions.Register(ui.Navigation, ui.Views, ui.Status);
    }
    private void OnModuleStopping(IModuleActivation module)
    {
        if (_uiRegistrations.Remove(module, out var registration)) registration.Dispose();
    }
    // 本地 MCP 端点：默认开启，仅监听 127.0.0.1；端口占用等失败只记诊断，不阻止应用启动。
    private static TaskMcpServer? StartMcp(IHostSettingSource hostSettings, Mosaic.Tasks.Core.TasksModule? tasks, IDiagnosticSink diagnostics)
    {
        if (tasks is null || hostSettings.GetValue("mcp.server.enabled") is false) return null;
        var port = hostSettings.GetValue("mcp.server.port") is int configured && configured is >= 1024 and <= 65535 ? configured : 39217;
        var server = new TaskMcpServer(tasks.Api, diagnostics, port);
        return server.Start() ? server : null;
    }

    private static LogLevel ResolveLogLevel(IHostSettingSource hostSettings) =>
        (hostSettings.GetValue("logging.level") as string) switch
        {
            "Debug" => LogLevel.Debug,
            "Warning" => LogLevel.Warning,
            "Error" => LogLevel.Error,
            "None" => LogLevel.None,
            _ => LogLevel.Information
        };
    private static int ResolveLogRetention(IHostSettingSource hostSettings) =>
        hostSettings.GetValue("logging.retentionDays") is int days ? days : 0;
    private sealed class IdGenerator : IIdGenerator { public Guid NewId() => Guid.NewGuid(); }
}
