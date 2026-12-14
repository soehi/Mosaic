using Mosaic.Auth.Contracts;
using Mosaic.Auth.Core;
using Mosaic.Auth.Http;
using Mosaic.Auth.Windows;
using Mosaic.Auth.Wpf;
using Mosaic.Contracts;
using Mosaic.FloatingWindows.Sqlite;
using Mosaic.FloatingWindows.Wpf;
using Mosaic.Maintenance.Contracts;
using Mosaic.Maintenance.Windows;
using Mosaic.Maintenance.Wpf;
using Mosaic.ReleaseSummary;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mosaic.Presentation.Contracts;
using Mosaic.Settings.Core;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Sqlite;
using Mosaic.Settings.Wpf;
using Mosaic.Storage.Contracts;
using Mosaic.Storage.Sqlite;
using Mosaic.Sync.Core;
using Mosaic.Sync.Http;
using Mosaic.Tasks.Core;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Sqlite;
using Mosaic.Tasks.Wpf;
using Mosaic.DesktopPresence.Contracts;
using Mosaic.DesktopPresence.Wpf;

namespace Mosaic.Desktop;

internal sealed class ModuleRuntimeContext(
    AppPaths paths,
    StorageConfiguration storageConfiguration,
    TimeProvider clock,
    IIdGenerator ids,
    IDiagnosticSink diagnostics,
    IUiDispatcher dispatcher,
    IUserDialogService dialogs)
{
    internal AppPaths Paths { get; } = paths;
    internal StorageConfiguration StorageConfiguration { get; } = storageConfiguration;
    internal TimeProvider Clock { get; } = clock;
    internal IIdGenerator Ids { get; } = ids;
    internal IDiagnosticSink Diagnostics { get; } = diagnostics;
    internal IUiDispatcher Dispatcher { get; } = dispatcher;
    internal IUserDialogService Dialogs { get; } = dialogs;
    internal List<ISettingSource> DeferredSettingSources { get; } = [];
    internal bool ConfigurationExisted { get; init; } = true;
    internal SettingsPageRegistry SettingsPages { get; } = new();
    internal SqliteModule? Storage { get; set; }
    internal TasksSqliteModule? Repository { get; set; }
    internal TasksModule? Tasks { get; set; }
    internal SettingsSqliteModule? SettingsRepository { get; set; }
    internal SettingsModule? Settings { get; set; }
    internal IHostSettingSource? HostSettings { get; init; }
    internal required IDesktopWindowHost WindowHost { get; init; }
    internal ICompanionViewFactory? CompanionFactory { get; set; }
    internal IDesktopPresenceApi? Presence { get; set; }
    internal IReleaseSummaryApi? ReleaseSummary { get; set; }
    internal FloatingWindowsSqliteModule? FloatingStorage {get;set;}
    internal FloatingWindowsModule? Floating {get;set;}
    internal IFloatingContentFactory? FloatingFactory {get;set;}
    internal IFloatingDetachSource? DetachSource {get;set;}
    internal HttpAuthModule? AuthTransport { get; set; }
    internal AuthWindowsModule? AuthSecrets { get; set; }
    internal AuthModule? Auth { get; set; }
    internal HttpSyncModule? SyncTransport { get; set; }
    internal SyncModule? Sync { get; set; }
    internal SyncConnectionStatusSource? ConnectionStatus { get; set; }
    internal WindowsMaintenanceService? Maintenance { get; set; }
    internal IApplicationLifecycle? Lifecycle { get; init; }
}

internal static class BuiltInModuleCatalog
{
    // The lists below are the only metadata resolved during static initialization. Module manifests and
    // factories live in individual methods so the CLR only loads a module assembly when its id is asked
    // for; the previous dictionary initializer evaluated every module's Definition eagerly and pulled all
    // Mosaic.* assemblies into a shell-only process (N57: 31 assemblies for three enabled modules).
    internal static string[] DefaultModules { get; } =
    [
        "storage-sqlite",
        "tasks-sqlite",
        "tasks-core",
        "tasks-ui",
        "settings-sqlite",
        "settings-core",
        "desktop-presence",
        "release-summary",
        "floating-windows-sqlite",
        "floating-windows",
        "settings-ui",
        "auth-http",
        "auth-windows",
        "auth-core",
        "sync-http",
        "sync-core",
        "auth-ui",
        "maintenance-ui"
    ];

    internal static Dictionary<string, string> DefaultProviders { get; } = new(StringComparer.Ordinal)
    {
        ["sqlite.session@1"] = "storage-sqlite",
        ["startup.installation-state@1"] = "storage-sqlite",
        ["storage.relocation@1"] = "storage-sqlite",
        ["tasks.repository@1"] = "tasks-sqlite",
        ["tasks.transfer-repository@1"] = "tasks-sqlite",
        ["tasks.sync.store@1"] = "tasks-sqlite",
        ["tasks.api@1"] = "tasks-core",
        ["tasks.create-once@1"] = "tasks-core",
        ["tasks.changes@1"] = "tasks-core",
        ["tasks.transfer@1"] = "tasks-core",
        ["tasks.attachments@1"] = "tasks-core",
        ["presence.tasks-view@1"] = "tasks-ui",
        ["floating.task-content@1"] = "tasks-ui",
        ["floating.detach-source@1"] = "tasks-ui",
        ["settings.repository@1"] = "settings-sqlite",
        ["settings.api@1"] = "settings-core",
        ["desktop.presence@1"] = "desktop-presence",
        ["release.summary@1"] = "release-summary",
        ["floating.repository@1"] = "floating-windows-sqlite",
        ["floating.windows@1"] = "floating-windows",
        ["auth.transport@1"] = "auth-http",
        ["auth.secrets@1"] = "auth-windows",
        ["auth.api@1"] = "auth-core",
        ["sync.transport@1"] = "sync-http",
        ["sync.api@1"] = "sync-core",
        ["app.maintenance@1"] = "maintenance-ui"
    };

    internal static IReadOnlyDictionary<string, ModuleManifest> Definitions { get; } = new DefinitionMap();

    internal static IModuleActivation Create(ModuleRuntimeContext context, ModuleManifest manifest) => manifest.Id switch
    {
        "storage-sqlite" => CreateStorageSqlite(context),
        "tasks-sqlite" => CreateTasksSqlite(context),
        "tasks-core" => CreateTasksCore(context),
        "tasks-ui" => CreateTasksUi(context),
        "settings-sqlite" => CreateSettingsSqlite(context),
        "settings-core" => CreateSettingsCore(context),
        "desktop-presence" => CreateDesktopPresence(context),
        "release-summary" => CreateReleaseSummary(context),
        "floating-windows-sqlite" => CreateFloatingWindowsSqlite(context),
        "floating-windows" => CreateFloatingWindows(context),
        "settings-ui" => CreateSettingsUi(context),
        "auth-http" => CreateHttpAuth(context),
        "auth-windows" => CreateAuthWindows(context),
        "auth-core" => CreateAuthCore(context),
        "sync-http" => CreateHttpSync(context),
        "sync-core" => CreateSyncCore(context),
        "auth-ui" => CreateAuthUi(context),
        "maintenance-ui" => CreateMaintenanceUi(context),
        _ => throw new ConfigurationException("未知模块。")
    };

    // NoInlining guarantees a call only resolves that module's assembly; otherwise the JIT could fold a
    // one-line definition helper into the dispatcher and load every assembly up front again.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModuleManifest? TryGetDefinition(string id) => id switch
    {
        "storage-sqlite" => StorageSqliteDefinition(),
        "tasks-sqlite" => TasksSqliteDefinition(),
        "tasks-core" => TasksCoreDefinition(),
        "tasks-ui" => TasksUiDefinition(),
        "settings-sqlite" => SettingsSqliteDefinition(),
        "settings-core" => SettingsCoreDefinition(),
        "desktop-presence" => DesktopPresenceDefinition(),
        "release-summary" => ReleaseSummaryDefinition(),
        "floating-windows-sqlite" => FloatingWindowsSqliteDefinition(),
        "floating-windows" => FloatingWindowsDefinition(),
        "settings-ui" => SettingsUiDefinition(),
        "auth-http" => HttpAuthDefinition(),
        "auth-windows" => AuthWindowsDefinition(),
        "auth-core" => AuthCoreDefinition(),
        "sync-http" => HttpSyncDefinition(),
        "sync-core" => SyncCoreDefinition(),
        "auth-ui" => AuthUiDefinition(),
        "maintenance-ui" => MaintenanceUiDefinition(),
        _ => null
    };

    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest StorageSqliteDefinition() => SqliteModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest TasksSqliteDefinition() => TasksSqliteModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest TasksCoreDefinition() => TasksModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest TasksUiDefinition() => TasksUiModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest SettingsSqliteDefinition() => SettingsSqliteModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest SettingsCoreDefinition() => SettingsModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest DesktopPresenceDefinition() => DesktopPresenceModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest ReleaseSummaryDefinition() => ReleaseSummaryModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest FloatingWindowsSqliteDefinition() => FloatingWindowsSqliteModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest FloatingWindowsDefinition() => FloatingWindowsModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest SettingsUiDefinition() => SettingsUiModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest HttpAuthDefinition() => HttpAuthModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest AuthWindowsDefinition() => AuthWindowsModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest AuthCoreDefinition() => AuthModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest HttpSyncDefinition() => HttpSyncModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest SyncCoreDefinition() => SyncModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest AuthUiDefinition() => AuthUiModule.Definition;
    [MethodImpl(MethodImplOptions.NoInlining)] private static ModuleManifest MaintenanceUiDefinition() => MaintenanceUiModule.Definition;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateStorageSqlite(ModuleRuntimeContext context)
    {
        var databasePath = context.Paths.Database(context.StorageConfiguration);
        context.Storage = new(new(
            databasePath,
            StorageIntSetting(context.HostSettings, "storage.queueCapacity"),
            StorageIntSetting(context.HostSettings, "storage.busyTimeoutSeconds"),
            StorageIntSetting(context.HostSettings, "storage.backupRetention"),
            context.HostSettings?.GetValue("storage.journalMode") as string == "Wal" ? SqliteJournalMode.Wal : SqliteJournalMode.Delete,
            context.HostSettings?.GetValue("storage.connectionMode") as string == "PooledPerOperation" ? SqliteConnectionMode.PooledPerOperation : SqliteConnectionMode.ReusedSingle,
            context.ConfigurationExisted),
            context.Diagnostics,
            new SqliteStorageRelocation(databasePath, context.Paths.ConfigDirectory));
        context.DeferredSettingSources.Add(context.Storage.Settings);
        return context.Storage;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateTasksSqlite(ModuleRuntimeContext context)
    {
        context.Repository = new(context.Storage?.Session ?? throw new InvalidOperationException("Storage was not assembled before task repository."));
        return context.Repository;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateTasksCore(ModuleRuntimeContext context)
    {
        context.Tasks = new(new(
            context.Repository?.Repository ?? throw new InvalidOperationException("Task repository was not assembled before task core."),
            context.Clock,
            context.Ids,
            new Mosaic.Kernel.ModuleExecutionGate(),
            context.Diagnostics,
            context.Settings?.Api,
            context.Repository?.TransferRepository,
            context.Repository?.AttachmentRepository,
            Path.Combine(context.Paths.Root, "Attachments")));
        return context.Tasks;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateTasksUi(ModuleRuntimeContext context)
    {
        // 账户与同步模块在任务 UI 之后装配，访问器在首次读取时才解析。
        var connectionStatus = new SyncConnectionStatusSource(
            () => context.Auth?.Api,
            () => context.Sync?.Api);
        context.ConnectionStatus = connectionStatus;
        var module = new TasksUiModule(new(
            context.Tasks?.Api ?? throw new InvalidOperationException("Task API was not assembled before task UI."),
            context.Dispatcher,
            context.Dialogs,
            context.Diagnostics,
            context.Settings?.Api, context.Tasks?.Changes, Attachments: context.Tasks?.Attachments,
            ConnectionStatus: connectionStatus));
        context.FloatingFactory=module.FloatingFactory;
        context.DetachSource=module.DetachSource;
        context.CompanionFactory = module.CompanionFactory;
        return module;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateSettingsSqlite(ModuleRuntimeContext context)
    {
        context.SettingsRepository = new(new(context.Storage?.Session ?? throw new InvalidOperationException("Storage was not assembled before settings repository.")));
        return context.SettingsRepository;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateSettingsCore(ModuleRuntimeContext context)
    {
        context.Settings = new(new(
            context.SettingsRepository?.Repository ?? throw new InvalidOperationException("Settings repository was not assembled before settings core."),
            context.HostSettings,
            new Mosaic.Kernel.ModuleExecutionGate(),
            context.Diagnostics,
            DeferredSources: context.DeferredSettingSources.ToArray()));
        return context.Settings;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateDesktopPresence(ModuleRuntimeContext context)
    {
        var module = new DesktopPresenceModule(new(context.WindowHost,
            context.CompanionFactory ?? throw new InvalidOperationException("Task companion capability was not assembled."),
            context.Settings?.Api ?? throw new InvalidOperationException("Settings capability was not assembled."),
            context.Dispatcher, context.Diagnostics,
            () => File.Exists(context.Paths.PeekFilterPreference) ? File.ReadAllText(context.Paths.PeekFilterPreference) : null));
        context.Presence = module.Api;
        return module;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateReleaseSummary(ModuleRuntimeContext context)
    {
        var assembly = typeof(BuiltInModuleCatalog).Assembly;
        var published = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(item => item.Key == "MosaicPublishedBuild" && item.Value == "true");
        var path = Path.Combine(AppContext.BaseDirectory, "release-manifest.json");
        var input = new ReleaseSummaryStartupInput(File.Exists(path) ? File.ReadAllText(path) : "", assembly.GetName().Version!.ToString(3), published);
        var module = new ReleaseSummaryModule(new(context.Tasks!.CreateOnceApi, context.Settings!.Api, context.Diagnostics, input));
        context.ReleaseSummary = module.Api;
        return module;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateFloatingWindowsSqlite(ModuleRuntimeContext context)
    {
        context.FloatingStorage=new(context.Storage!.Session);return context.FloatingStorage;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateFloatingWindows(ModuleRuntimeContext context)
    {
        context.Floating=new(new(context.FloatingStorage!.Repository,context.FloatingFactory!,context.DetachSource!,context.Settings!.Api,context.Dispatcher,context.Diagnostics,async()=>
        {
            if(context.Presence is {} presence){var restored=await presence.RequestRestoreAsync();if(!restored.IsSuccess)throw new InvalidOperationException(restored.Error!.Message);}
            else await context.WindowHost.RestoreMainWindowAsync();
        }));return context.Floating;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateSettingsUi(ModuleRuntimeContext context)
    {
        return new SettingsUiModule(new(
            context.Settings?.Api ?? throw new InvalidOperationException("Settings API was not assembled before settings UI."),
            context.Dispatcher,
            context.Dialogs,
            context.Diagnostics,
            context.SettingsPages));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateHttpAuth(ModuleRuntimeContext context)
    {
        context.AuthTransport = new(context.Clock);
        return context.AuthTransport;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateAuthWindows(ModuleRuntimeContext context)
    {
        context.AuthSecrets = new(context.Paths.AuthSecrets);
        return context.AuthSecrets;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateAuthCore(ModuleRuntimeContext context)
    {
        context.Auth = new(new(
            context.AuthTransport?.Transport ?? throw new InvalidOperationException("Account transport was not assembled before account core."),
            context.AuthSecrets?.Secrets ?? throw new InvalidOperationException("Account secret store was not assembled before account core."),
            context.Settings?.Api ?? throw new InvalidOperationException("Settings core was not assembled before account core."),
            context.Clock,
            new Mosaic.Kernel.ModuleExecutionGate(),
            context.Diagnostics,
            typeof(BuiltInModuleCatalog).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0",
            context.AuthTransport?.PairingTransport ?? throw new InvalidOperationException("Pairing transport was not assembled before account core.")));
        return context.Auth;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateHttpSync(ModuleRuntimeContext context)
    {
        context.SyncTransport = new(context.Clock);
        return context.SyncTransport;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateSyncCore(ModuleRuntimeContext context)
    {
        context.Sync = new(new(
            context.Auth?.Api ?? throw new InvalidOperationException("Account API was not assembled before backup core."),
            context.SyncTransport?.Transport ?? throw new InvalidOperationException("Backup transport was not assembled before backup core."),
            context.Tasks?.Transfer ?? throw new InvalidOperationException("Task transfer was not assembled before backup core."),
            context.Repository?.SyncStore ?? throw new InvalidOperationException("Task sync store was not assembled before sync core."),
            context.Settings?.Api ?? throw new InvalidOperationException("Settings core was not assembled before backup core."),
            new Mosaic.Kernel.ModuleExecutionGate(),
            context.Diagnostics,
            context.SettingsRepository?.CreateRestoreTransaction(),
            context.Settings?.Validator,
            context.Clock,
            context.Tasks?.Changes));
        return context.Sync;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateAuthUi(ModuleRuntimeContext context)
    {
        return new AuthUiModule(new(
            context.Auth?.Api ?? throw new InvalidOperationException("Account API was not assembled before account UI."),
            context.Auth?.Pairing ?? throw new InvalidOperationException("Pairing API was not assembled before account UI."),
            context.Sync?.Api ?? throw new InvalidOperationException("Backup API was not assembled before account UI."),
            context.Settings?.Api ?? throw new InvalidOperationException("Settings API was not assembled before account UI."),
            context.Dispatcher,
            context.Dialogs,
            context.Diagnostics,
            context.SettingsPages));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModuleActivation CreateMaintenanceUi(ModuleRuntimeContext context)
    {
        var relocation = context.Storage?.GetCapability(new("storage.relocation", 1)) as IStorageRelocation
            ?? throw new InvalidOperationException("Storage relocation capability was not assembled before maintenance UI.");
        context.Maintenance = new(context.Paths.Root);
        return new MaintenanceUiModule(new(
            relocation,
            context.Maintenance,
            context.Lifecycle ?? throw new InvalidOperationException("Application lifecycle was not supplied to maintenance UI."),
            context.Dialogs,
            context.Diagnostics,
            context.SettingsPages,
            new DesktopConfigurationHealthCheck(context.Paths)));
    }

    private sealed class DefinitionMap : IReadOnlyDictionary<string, ModuleManifest>
    {
        public ModuleManifest this[string key] =>
            TryGetValue(key, out var manifest) ? manifest : throw new KeyNotFoundException(key);

        public IEnumerable<string> Keys => DefaultModules;

        public IEnumerable<ModuleManifest> Values => DefaultModules.Select(id => this[id]).ToArray();

        public int Count => DefaultModules.Length;

        public bool ContainsKey(string key) => TryGetDefinition(key) is not null;

        public bool TryGetValue(string key, out ModuleManifest value)
        {
            var manifest = TryGetDefinition(key);
            value = manifest!;
            return manifest is not null;
        }

        public IEnumerator<KeyValuePair<string, ModuleManifest>> GetEnumerator()
        {
            foreach (var id in DefaultModules) yield return new(id, this[id]);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static int StorageIntSetting(IHostSettingSource? hostSettings, string id)
    {
        var definition = new StorageSettingSource().Definitions.FirstOrDefault(item => item.Id == id)
            ?? throw new ConfigurationException("未知存储设置：" + id);
        var fallback = definition.DefaultValue is int value ? value : throw new ConfigurationException("存储设置默认值无效：" + id);
        var minimum = definition.Min is int min ? min : int.MinValue;
        var maximum = definition.Max is int max ? max : int.MaxValue;
        return hostSettings?.GetValue(id) is int configured && configured >= minimum && configured <= maximum
            ? configured
            : fallback;
    }
}
