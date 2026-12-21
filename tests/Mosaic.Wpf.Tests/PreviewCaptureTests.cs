using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Core;
using Mosaic.Settings.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class PreviewCaptureTests
{
    [Fact]
    public Task Write_required_responsive_previews_to_artifacts() => Sta.Run(async () =>
    {
        var root = FindRepositoryRoot();
        var output = Path.Combine(root, "artifacts", "ui-preview");
        Directory.CreateDirectory(output);
        UiTestApplication.EnsureTheme();

        await CaptureShell(output, 1504, 1012, "shell-wide.png");
        await CaptureShell(output, 1100, 720, "shell-1100-rail.png");
        await CaptureTasksOnly(output, 1100, 720, "tasks-fixed-right-1100.png", selectTask: true);
        await CaptureTasksOnly(output, 1504, 1012, "tasks-fixed-right-1504.png", selectTask: true);
        await CaptureSettings(output, 1504, 1012, "settings-advanced-off.png");
        await CaptureSettings(output, 1504, 1012, "settings-advanced-on.png", advanced: true);
        await CaptureShell(output, 760, 620, "shell-760-rail.png");
        await CaptureShell(output, 760, 620, "shell-rail-dot-only.png");
        await CaptureTasksOnly(output, 760, 620, "tasks-detail-760.png", selectTask: true);
        await CaptureTasksOnly(output, 920, 780, "tasks-detail-920.png", selectTask: true);
        await CaptureTasksOnly(output, 480, 480, "tasks-list-480.png", selectTask: false);
        await CaptureTasksOnly(output, 460, 640, "tasks-list-narrow.png", selectTask: false);
        await CaptureTasksOnly(output, 460, 640, "tasks-list-narrow-dark.png", selectTask: false, MosaicThemeVariant.Dark);
        await CaptureTasksOnly(output, 460, 640, "tasks-empty.png", selectTask: false, empty: true);
        await CaptureSettings(output, 1220, 780, "settings-wide.png");
        await CaptureSettings(output, 760, 620, "settings-760.png");
        await CaptureSettings(output, 1100, 720, "settings-dark.png", variant: MosaicThemeVariant.Dark);
        await CaptureSettings(output, 1100, 720, "settings-high-contrast.png", variant: MosaicThemeVariant.HighContrast);
    });

    [Fact]
    public Task Write_fluent_workspace_preview_matrix() => Sta.Run(async () =>
    {
        var output = EvidenceDirectory();
        UiTestApplication.EnsureTheme();
        var originalLanguage = MosaicLocalizationManager.Current;
        try
        {
            foreach (var variant in new[] { MosaicThemeVariant.Light, MosaicThemeVariant.Dark, MosaicThemeVariant.HighContrast })
            {
                MosaicLocalizationManager.SetLanguage(variant == MosaicThemeVariant.Dark ? MosaicLanguage.English : MosaicLanguage.Chinese);
                var suffix = variant.ToString().ToLowerInvariant();
                await CaptureShell(output, 1280, 800, $"workspace-{suffix}.png", variant);
                await CaptureShell(output, 760, 620, $"workspace-compact-{suffix}.png", variant);
                await CaptureTasksOnly(output, 880, 680, $"task-editor-{suffix}.png", selectTask: true, variant);
                await CaptureSettings(output, 760, 620, $"settings-{suffix}.png", advanced: true, variant);
            }
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(originalLanguage);
        }
    });

    internal static string EvidenceDirectory()
    {
        var output = Path.Combine(FindRepositoryRoot(), "artifacts", "desktop-fluent-ui", "sta");
        Directory.CreateDirectory(output);
        return output;
    }

    private static async Task CaptureShell(string output, double width, double height, string fileName,
        MosaicThemeVariant variant = MosaicThemeVariant.Light)
    {
        var registry = new ContributionRegistry();
        var dialogs = new Dialogs();
        var (api, tasks, settingsUi) = await CreateAssemblyAsync(dialogs);
        using var tasksRegistration = registry.Register(tasks.Navigation, tasks.Views);
        using var settingsRegistration = registry.Register(settingsUi.Navigation, settingsUi.Views);
        var shell = new ShellWindow(registry, dialogs, api)
        {
            Width = width,
            Height = height,
            Left = -4000,
            Top = -4000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        AddLanguage(shell.Resources, "Mosaic.Shell.Wpf", "Mosaic.Tasks.Wpf", "Mosaic.Settings.Wpf");
        MosaicThemeManager.Apply(shell.Resources, variant);
        await shell.InitializeAsync();
        shell.MinWidth = 640;
        shell.MinHeight = 480;
        shell.Width = width;
        shell.Height = height;
        shell.Show();
        shell.UpdateLayout();
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        Render(shell, width, height, Path.Combine(output, fileName));
        await shell.DisposeAsync();
        shell.Close();
        await settingsUi.DisposeAsync();
        await tasks.DisposeAsync();
    }

    [Fact]
    public Task Write_task_editor_previews_to_artifacts() => Sta.Run(async () =>
    {
        var output = Path.Combine(FindRepositoryRoot(), "artifacts", "ui-preview");
        Directory.CreateDirectory(output);
        UiTestApplication.EnsureTheme();
        foreach (var variant in new[] { MosaicThemeVariant.Light, MosaicThemeVariant.Dark })
        {
            await CaptureTaskEditor(output, variant == MosaicThemeVariant.Dark ? "task-editor-dark.png" : "task-editor-light.png", variant);
        }
    });

    private static async Task CaptureTaskEditor(string output, string fileName, MosaicThemeVariant variant)
    {
        var dialogs = new Dialogs();
        await using var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        var page = Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext!;
        var select = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskItemDto>>(
            model.GetType().GetProperty("SelectCommand")!.GetValue(model));
        await select.ExecuteAsync(Api.First);
        var window = new Mosaic.Tasks.Wpf.Views.TaskEditorWindow((Mosaic.Tasks.Wpf.Internal.TasksViewModel)model)
        {
            Left = -4000,
            Top = -4000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        var resources = LoadTheme();
        AddLanguage(resources, "Mosaic.Tasks.Wpf");
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{variant}.xaml", UriKind.Relative)
        });
        window.Resources.MergedDictionaries.Add(resources);
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        Arrange(root, 560, 760);
        Render(root, 560, 760, Path.Combine(output, fileName));
        window.CloseWithoutPrompt();
        await page.Controller.DisposeAsync();
    }

    private static async Task CaptureTasksOnly(
        string output,
        double width,
        double height,
        string fileName,
        bool selectTask,
        MosaicThemeVariant variant = MosaicThemeVariant.Light,
        bool empty = false)
    {
        var dialogs = new Dialogs();
        await using var module = new TasksUiModule(new(new Api { Empty = empty }, new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        var page = Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
        await page.Controller.InitializeAsync();
        if (selectTask)
        {
            var select = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskItemDto>>(
                page.View.DataContext.GetType().GetProperty("SelectCommand")!.GetValue(page.View.DataContext));
            await select.ExecuteAsync(Api.First);
        }
        var resources = LoadTheme();
        AddLanguage(resources, "Mosaic.Tasks.Wpf");
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{variant}.xaml", UriKind.Relative)
        });
        var host = new Grid { Resources = resources };
        host.Children.Add(page.View);
        Arrange(host, width, height);
        Render(host, width, height, Path.Combine(output, fileName));
        await page.Controller.DisposeAsync();
    }

    private static async Task CaptureSettings(string output, double width, double height, string fileName, bool advanced = false,
        MosaicThemeVariant variant = MosaicThemeVariant.Light)
    {
        var dialogs = new Dialogs();
        var (api, tasks, module) = await CreateAssemblyAsync(dialogs);
        var page = Assert.Single(module.Views).Factory.Create();
        await page.Controller.InitializeAsync();
        page.View.DataContext.GetType().GetProperty("ShowAdvanced")!.SetValue(page.View.DataContext, advanced);
        var resources = new ResourceDictionary();
        resources.MergedDictionaries.Add(LoadTheme());
        AddLanguage(resources, "Mosaic.Settings.Wpf");
        resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{variant}.xaml", UriKind.Relative)
        });
        var host = new Grid { Resources = resources };
        host.Children.Add(page.View);
        Arrange(host, width, height);
        Render(host, width, height, Path.Combine(output, fileName));
        await page.Controller.DisposeAsync();
        await module.DisposeAsync();
        await tasks.DisposeAsync();
    }

    private static async Task<(SettingsApi Api, TasksUiModule Tasks, SettingsUiModule Settings)> CreateAssemblyAsync(Dialogs dialogs)
    {
        var collector = new SettingsCollector();
        var dispatcher = new UiDispatcher(Dispatcher.CurrentDispatcher);
        var diagnostics = new Diagnostics();
        var tasks = new TasksUiModule(new(new Api(), dispatcher, dialogs, diagnostics, collector));
        await tasks.ActivateAsync();
        var api = new SettingsApi(collector.Definitions);
        var settings = new SettingsUiModule(new(api, dispatcher, dialogs, diagnostics));
        await settings.ActivateAsync();
        return (api, tasks, settings);
    }

    internal static void Render(FrameworkElement element, double width, double height, string path)
    {
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(width)),
            Math.Max(1, (int)Math.Ceiling(height)),
            96,
            96,
            PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static void AddLanguage(ResourceDictionary resources, params string[] assemblies)
    {
        // Capture owns its dictionaries because Application.Resources can be on a different STA.
        var language = MosaicLocalizationManager.Current == MosaicLanguage.English ? "en" : "zh";
        foreach (var assembly in assemblies)
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{assembly};component/Localization/{language}.xaml", UriKind.Relative)
            });
    }

    private static ResourceDictionary LoadTheme()
    {
        var uri = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative);
        return Assert.IsType<ResourceDictionary>(Application.LoadComponent(uri));
    }

    internal static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaic.sln"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate Mosaic.sln.");
    }

    private sealed class Dialogs : IUserDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }

    private sealed class SettingsCollector : ISettingsCore
    {
        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) => TestSettingsSession.OpenAsync(this);
        private readonly List<ISettingSource> _sources = [];
        public IReadOnlyList<SettingDefinition> Definitions =>
            new ShellSettingSource().Definitions
                .Concat(_sources.SelectMany(item => item.Definitions))
                .ToArray();
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success(Definitions));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(
                Definitions.ToDictionary(item => item.Id, item => item.DefaultValue, StringComparer.Ordinal)));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
            IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public IDisposable Register(ISettingSource source)
        {
            _sources.Add(source);
            return new Registration(() => _sources.Remove(source));
        }
        private sealed class Registration(Action onDispose) : IDisposable
        {
            private int _disposed;
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
        }
    }

    private sealed class SettingsApi(IReadOnlyList<SettingDefinition> definitions) : ISettingsApi
    {
        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) => TestSettingsSession.OpenAsync(this);
        public IReadOnlyList<SettingDefinition> Definitions { get; } = definitions;
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success(Definitions));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(
                Definitions.ToDictionary(item => item.Id, item => item.DefaultValue, StringComparer.Ordinal)));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
            IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
    }

    private sealed class Api : ITasksApi
    {
        public static TaskItemDto First { get; } = new(
            Guid.NewGuid(),
            "完成产品方案初稿",
            "整理需求、画出主流程，并标注下一步需要确认的问题。",
            false,
            DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(-1),
            3)
        {
            AttachmentCount = 2,
            PlannedDateUtc = DateOnly.FromDateTime(DateTime.Now)
        };
        private static readonly TaskItemDto Second = new(
            Guid.NewGuid(),
            "给任务页补上窄窗口布局",
            "验证 760 宽度下列表与编辑器上下排布，底部操作栏保持可见。",
            true,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            1);
        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(First with { Title = request.Title, Notes = request.Notes }));
        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(id == First.Id ? First : Second));
        public bool Empty { get; init; }
        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Empty ? [] : new[] { First, Second }));
        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(First with { Title = request.Title, Notes = request.Notes }));
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success((request.Id == First.Id ? First : Second) with { IsCompleted = request.IsCompleted }));
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskConstraintsDto>.Success(new(200, 20_000, true, false, 1, 50, 10)));
    
        public async Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default)
        {
            var listed = await ListAsync(query, cancellationToken);
            return listed.IsSuccess
                ? OperationResult<TaskCountsDto>.Success(new(listed.Value.Count, listed.Value.Count(task => !task.IsCompleted)))
                : OperationResult<TaskCountsDto>.Failure(listed.Error!);
        }
}
}
