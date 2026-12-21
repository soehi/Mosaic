using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf;
using Mosaic.Tasks.Wpf.Internal;
using Mosaic.Tasks.Wpf.Views;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class ResponsiveLayoutTests
{
    [Fact]
    public Task Tasks_view_embeds_the_editor_when_the_model_requests_it() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await CreateTaskPage(api, new Dialogs());
        var host = new Window
        {
            Content = page.View,
            Width = 1220,
            Height = 780,
            Left = -4000,
            Top = -4000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        host.Resources.MergedDictionaries.Add(LoadTheme());
        host.Show();
        try
        {
            await page.Controller.InitializeAsync();
            Assert.True(page.View.IsLoaded);
            await Get<IAsyncRelayCommand>(page.View.DataContext, "NewCommand").ExecuteAsync(null);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            var editorPane = Assert.IsType<TaskEditorView>(page.View.FindName("TaskEditorPane"));
            Assert.Equal(Visibility.Visible, editorPane.Visibility);
            Assert.Same(page.View.DataContext, editorPane.DataContext);

            var model = page.View.DataContext!;
            await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal(Visibility.Collapsed, editorPane.Visibility);
        }
        finally
        {
            host.Close();
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Task_page_embeds_the_editor_and_keeps_the_list_visible_in_wide_layout() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await CreateTaskPage(api, new Dialogs());
        var view = page.View;
        view.Resources.MergedDictionaries.Add(LoadTheme());
        await page.Controller.InitializeAsync();

        var model = (TasksViewModel)view.DataContext!;
        var editorModel = Get<object>(model, "Editor");
        var list = Assert.IsType<Grid>(view.FindName("TaskListPane"));

        Arrange(view, 1220, 780);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(view, 920, 780);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(view, 839, 620);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(view, 1220, 780);
        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        view.UpdateLayout();
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        var editor = Assert.IsType<TaskEditorView>(view.FindName("TaskEditorPane"));
        // 编辑器内嵌在页面里：宽屏占右侧列列表仍可见；窄屏整页替换列表。
        Assert.Equal(Visibility.Visible, list.Visibility);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        // 返回列表按钮只在窄屏整页模式显示；宽屏下点列表即可切换。
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(editor.FindName("CompactNavigationBar")).Visibility);
        // 操作按钮不再显示：保存改为内联自动保存，归档/删除/重新加载收进右键菜单。
        Assert.Null(editor.FindName("EditorActionBar"));
        Assert.Null(editor.FindName("DeleteButton"));

        Set(editorModel, "Title", "断点往返后仍未保存的标题");
        Arrange(view, 760, 620);
        Assert.Equal(Visibility.Collapsed, list.Visibility);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Assert.Equal(Visibility.Visible, Assert.IsType<Border>(editor.FindName("CompactNavigationBar")).Visibility);
        Assert.Equal("断点往返后仍未保存的标题", Get<string>(editorModel, "Title"));

        Arrange(view, 1220, 780);
        Assert.Equal(Visibility.Visible, list.Visibility);
        Assert.Equal("断点往返后仍未保存的标题", Get<string>(editorModel, "Title"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Task_editor_stays_open_after_save_and_back_to_list_prompts_for_unsaved() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var dialogs = new Dialogs();
        var page = await CreateTaskPage(api, dialogs);
        page.View.Resources.MergedDictionaries.Add(LoadTheme());
        await page.Controller.InitializeAsync();
        var model = (TasksViewModel)page.View.DataContext!;
        var editorModel = Get<object>(model, "Editor");
        var editor = Assert.IsType<TaskEditorView>(page.View.FindName("TaskEditorPane"));

        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(Visibility.Visible, editor.Visibility);

        Set(editorModel, "Title", "未保存的标题");
        dialogs.Choice = UnsavedChoice.Cancel;
        await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
        Assert.Equal(1, dialogs.UnsavedPrompts);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(Visibility.Visible, editor.Visibility);

        dialogs.Choice = UnsavedChoice.Discard;
        await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
        Assert.Equal(2, dialogs.UnsavedPrompts);
        Assert.False(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(Visibility.Collapsed, editor.Visibility);

        // 保存成功后编辑器保持打开，继续查看/内联修改。
        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        Set(editorModel, "Title", "保存后保持打开");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal(1, api.Updates);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(Visibility.Visible, editor.Visibility);
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Back_to_list_honors_cancel_discard_and_save_choices() => Sta.Run(async () =>
    {
        var api = new Api();
        var dialogs = new Dialogs();
        var page = await CreateTaskPage(api, dialogs);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext!;
        var editorModel = Get<object>(model, "Editor");

        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        Set(editorModel, "Title", "未保存标题");

        dialogs.Choice = UnsavedChoice.Cancel;
        await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal("未保存标题", Get<string>(editorModel, "Title"));

        dialogs.Choice = UnsavedChoice.Discard;
        await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
        Assert.False(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(api.Item.Title, Get<string>(editorModel, "Title"));
        Assert.False(Get<bool>(editorModel, "IsDirty"));

        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        Set(editorModel, "Title", "保存后返回");
        dialogs.Choice = UnsavedChoice.Save;
        await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
        Assert.False(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal(1, api.Updates);
        Assert.False(Get<bool>(editorModel, "IsDirty"));

        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Shell_uses_top_navigation_bar_with_all_labels_visible() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var dialogs = new Dialogs();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);

        var shell = new ShellWindow(registry, dialogs)
        {
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        await shell.InitializeAsync();
        shell.Show();
        try
        {
            ResizeShell(shell, 1100, 720);
            Assert.Null(shell.FindName("SidebarColumn"));
            Assert.Null(shell.FindName("Sidebar"));
            var topBar = Assert.IsType<Border>(shell.FindName("TopBar"));
            Assert.True(topBar.ActualHeight >= 48);
            var navigation = Assert.IsType<ItemsControl>(shell.FindName("NavigationItems"));
            var panel = Assert.IsType<StackPanel>(navigation.ItemsPanel.LoadContent());
            Assert.Equal(Orientation.Horizontal, panel.Orientation);
            await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            shell.UpdateLayout();
            var buttons = FindVisualChildren<Button>(navigation).ToArray();
            Assert.Equal(2, buttons.Length);
            foreach (var button in buttons)
            {
                Assert.True(button.ActualWidth > 56);
                var label = Assert.Single(FindVisualChildren<TextBlock>(button), text => text.Name == "NavigationLabel");
                Assert.Equal(Visibility.Visible, label.Visibility);
                var position = button.TranslatePoint(new Point(), shell);
                Assert.True(position.X >= 0 && position.X + button.ActualWidth <= shell.ActualWidth + 0.5);
            }
            var version = Assert.IsType<TextBlock>(shell.FindName("VersionText"));
            Assert.Equal(Visibility.Visible, version.Visibility);
            var versionRight = version.TranslatePoint(new Point(version.ActualWidth, 0), shell);
            Assert.True(versionRight.X <= shell.ActualWidth + 0.5);

            ResizeShell(shell, 1504, 1012);
            Assert.All(FindVisualChildren<TextBlock>(shell).Where(text => text.Name == "NavigationLabel"),
                text => Assert.Equal(Visibility.Visible, text.Visibility));
        }
        finally
        {
            await shell.DisposeAsync();
            shell.Close();
            await module.DisposeAsync();
        }
    });

    [Fact]
    public Task Shell_consumes_window_and_page_margin_settings_and_ignores_legacy_sidebar_keys() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var dialogs = new Dialogs();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);

        var settings = new LayoutSettings();
        var shell = new ShellWindow(registry, dialogs, settings)
        {
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        await shell.InitializeAsync();

        Assert.Equal(1000, shell.Width);
        Assert.Equal(700, shell.Height);
        Assert.Equal(800, shell.MinWidth);
        Assert.Equal(600, shell.MinHeight);
        var pageContent = Assert.IsType<ContentControl>(shell.FindName("PageContent"));
        Assert.Equal(new Thickness(40, 36, 32, 32), pageContent.Margin);
        Assert.Null(shell.FindName("SidebarColumn"));

        await shell.DisposeAsync();
        shell.Close();
    });

    [Fact]
    public Task Over_compressed_task_views_keep_actions_and_text_operable() => Sta.Run(async () =>
    {
        var api = new Api();
        var page = await CreateTaskPage(api, new Dialogs());
        var view = page.View;
        view.Resources.MergedDictionaries.Add(LoadTheme());
        await page.Controller.InitializeAsync();

        var model = (TasksViewModel)view.DataContext!;
        var list = Assert.IsType<Grid>(view.FindName("TaskListPane"));

        Arrange(view, 420, 480);
        Assert.True(view.ActualWidth <= 420);
        Assert.Equal(Visibility.Visible, list.Visibility);
        var newTask = Assert.IsType<Button>(view.FindName("NewTaskButton"));
        Assert.True(newTask.ActualWidth >= 96);
        Assert.True(newTask.ActualHeight >= 40);

        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        var editor = Assert.IsType<TaskEditorView>(view.FindName("TaskEditorPane"));
        var form = Assert.IsType<ScrollViewer>(editor.FindName("FormScrollViewer"));
        var notes = Assert.IsType<TextBox>(editor.FindName("NotesTextBox"));

        // 窄屏：编辑器整页替换列表，内联编辑仍可操作。
        Arrange(view, 560, 480);
        Assert.Equal(Visibility.Collapsed, list.Visibility);
        Assert.Equal(Visibility.Visible, editor.Visibility);
        Arrange(editor, 560, 480);
        Assert.True(notes.ActualHeight >= 128);
        Assert.True(form.ExtentHeight >= form.ViewportHeight);
        Assert.Null(editor.FindName("EditorActionBar"));
        await page.Controller.DisposeAsync();
    });

    private static async Task<ViewPage> CreateTaskPage(ITasksApi api, IUserDialogService dialogs)
    {
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        return Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
    }

    private static void ResizeShell(ShellWindow shell, double width, double height)
    {
        shell.Width = width;
        shell.Height = height;
        shell.UpdateLayout();
    }

    [Fact]
    public Task Shell_starts_on_tasks_even_when_the_account_choice_is_still_open() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var dialogs = new Dialogs();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);

        // 手工制造“未完成首次账户选择”的状态：启动路径不应再被 settings.home 劫持。
        var settingsPages = new SettingsPageRegistry();
        var shell = new ShellWindow(registry, dialogs, null, settingsPages)
        {
            Left = -4000,
            Top = -4000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        shell.Resources.MergedDictionaries.Add(LoadTheme());

        await shell.InitializeAsync();

        Assert.Equal("tasks.navigation", Get<string>(shell.DataContext!, "CurrentNavigationId"));
        await shell.DisposeAsync();
    });

    [Fact]
    public Task View_toggle_switches_list_and_calendar_and_prefills_the_editor_date() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await CreateTaskPage(api, new Dialogs());
        var view = page.View;
        var host = new Window
        {
            Content = view,
            Width = 1220,
            Height = 780,
            Left = -4000,
            Top = -4000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        host.Resources.MergedDictionaries.Add(LoadTheme());
        host.Show();
        try
        {
            await page.Controller.InitializeAsync();
            var model = (TasksViewModel)view.DataContext!;
            var list = Assert.IsType<Grid>(view.FindName("TaskListPane"));
            var calendar = Assert.IsAssignableFrom<FrameworkElement>(view.FindName("CalendarPane"));
            var listToggle = Assert.IsType<Button>(view.FindName("ListViewButton"));
            var calendarToggle = Assert.IsType<Button>(view.FindName("CalendarViewButton"));
            Assert.Equal(Visibility.Visible, listToggle.Visibility);
            Assert.Equal(Visibility.Visible, list.Visibility);
            Assert.Equal(Visibility.Collapsed, calendar!.Visibility);

            calendarToggle.Command.Execute(null);
            view.UpdateLayout();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Collapsed, list.Visibility);
            Assert.Equal(Visibility.Visible, calendar.Visibility);

            var target = new DateOnly(DateTime.Now.Year, DateTime.Now.Month, 1);
            model.Calendar.AddTaskCommand.Execute(target);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var editor = Assert.IsType<TaskEditorView>(view.FindName("TaskEditorPane"));
            Assert.Equal(Visibility.Visible, editor.Visibility);
            var planned = Assert.IsType<DatePicker>(editor.FindName("PlannedDatePicker"));
            Assert.Equal(target.ToDateTime(TimeOnly.MinValue), planned.SelectedDate);
            Assert.Equal(Visibility.Visible, Assert.IsType<Grid>(editor.FindName("PlannedDateRow")).Visibility);

            listToggle.Command.Execute(null);
            view.UpdateLayout();
            Assert.Equal(Visibility.Visible, list.Visibility);
            Assert.Equal(Visibility.Collapsed, calendar.Visibility);

            await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
            host.Close();
        }
    });

    [Fact]
    public Task Compact_tasks_page_keeps_view_toggle_and_calendar_reachable() => Sta.Run(async () =>
    {
        var api = new Api();
        var page = await CreateTaskPage(api, new Dialogs());
        var view = page.View;
        view.Resources.MergedDictionaries.Add(LoadTheme());
        await page.Controller.InitializeAsync();
        Arrange(view, 760, 620);

        var calendarToggle = Assert.IsType<Button>(view.FindName("CalendarViewButton"));
        var listToggle = Assert.IsType<Button>(view.FindName("ListViewButton"));
        Assert.Equal(Visibility.Visible, calendarToggle.Visibility);
        Assert.True(calendarToggle.ActualWidth > 0);
        Assert.True(listToggle.ActualWidth > 0);

        calendarToggle.Command.Execute(null);
        view.UpdateLayout();
        Assert.Equal(Visibility.Visible, Assert.IsAssignableFrom<FrameworkElement>(view.FindName("CalendarPane")).Visibility);

        await page.Controller.DisposeAsync();
    });

    [Fact]
    public void Tasks_wpf_project_references_no_third_party_calendar_package()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Mosaic.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var project = Path.Combine(directory!.FullName, "src", "Modules", "Tasks", "Mosaic.Tasks.Wpf", "Mosaic.Tasks.Wpf.csproj");
        Assert.True(File.Exists(project), project);
        var packages = XDocument.Load(project).Descendants("PackageReference")
            .Select(element => (string?)element.Attribute("Include"))
            .Where(name => name is not null)
            .ToArray();
        Assert.All(packages, name => Assert.DoesNotContain("calendar", name!, StringComparison.OrdinalIgnoreCase));
    }

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static ResourceDictionary LoadTheme()
    {
        var uri = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative);
        return Assert.IsType<ResourceDictionary>(Application.LoadComponent(uri));
    }

    private static T Get<T>(object model, string property) =>
        (T)model.GetType().GetProperty(property)!.GetValue(model)!;

    private static void Set(object model, string property, object value) =>
        model.GetType().GetProperty(property)!.SetValue(model, value);

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private sealed class Dialogs : IUserDialogService
    {
        public UnsavedChoice Choice { get; set; } = UnsavedChoice.Cancel;
        public int UnsavedPrompts { get; private set; }
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync()
        {
            UnsavedPrompts++;
            return Task.FromResult(Choice);
        }
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }

    private sealed class LayoutSettings : ISettingsApi
    {
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success([]));

        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["startup.width"] = 1000,
                    ["startup.height"] = 700,
                    ["shell.window.minWidth"] = 800,
                    ["shell.window.minHeight"] = 600,
                    ["shell.sidebar.collapseBelowWidth"] = 900,
                    ["shell.sidebar.expandAtWidth"] = 920,
                    ["shell.sidebar.fullWidth"] = 200,
                    ["shell.sidebar.railWidth"] = 56,
                    ["shell.page.marginLeft"] = 40,
                    ["shell.page.marginTop"] = 36,
                    ["shell.page.marginRight"] = 32,
                    ["shell.page.marginBottom"] = 32
                }));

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
        public TaskItemDto Item { get; private set; } = new(
            Guid.NewGuid(),
            "完成产品方案初稿",
            "整理需求并记录下一步。",
            false,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            3);
        public int Updates { get; private set; }

        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Item with { Title = request.Title, Notes = request.Notes, PlannedDateUtc = request.PlannedDateUtc }));

        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Item));

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([Item]));

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Updates++;
            Item = Item with { Title = request.Title, Notes = request.Notes, Revision = request.ExpectedRevision + 1 };
            return Task.FromResult(OperationResult<TaskItemDto>.Success(Item));
        }

        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Item with { IsCompleted = request.IsCompleted }));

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
