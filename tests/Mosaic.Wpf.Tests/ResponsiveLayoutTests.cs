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
    public Task Tasks_view_opens_the_editor_window_when_the_model_requests_it() => Sta.Run(async () =>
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

            var field = typeof(TasksView).GetField("_editorWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var editorWindow = Assert.IsType<TaskEditorWindow>(field.GetValue(page.View));
            Assert.True(editorWindow.IsVisible);
            Assert.Equal("新建任务", editorWindow.Title);
            Assert.Same(page.View.DataContext, editorWindow.DataContext);

            var model = page.View.DataContext!;
            await Get<IAsyncRelayCommand>(model, "BackToListCommand").ExecuteAsync(null);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.False(editorWindow.IsVisible);
            Assert.Null(field.GetValue(page.View));
        }
        finally
        {
            host.Close();
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Task_page_keeps_the_list_full_and_opens_the_editor_in_a_separate_window() => Sta.Run(async () =>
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

        // 常驻编辑器容器已移除：视图里不再有 TaskEditorPane。
        Assert.Null(view.FindName("TaskEditorPane"));

        Arrange(view, 1220, 780);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(view, 920, 780);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(view, 839, 620);
        Assert.Equal(Visibility.Visible, list.Visibility);

        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        view.UpdateLayout();
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        // 弹窗不挤占列表：宽屏与窄屏列表都保持可见。
        Assert.Equal(Visibility.Visible, list.Visibility);
        Arrange(view, 760, 620);
        Assert.Equal(Visibility.Visible, list.Visibility);

        var window = new TaskEditorWindow(model);
        window.Resources.MergedDictionaries.Add(LoadTheme());
        var editor = Assert.IsType<TaskEditorView>(window.FindName("Editor"));
        var compactNavigation = Assert.IsType<Border>(editor.FindName("CompactNavigationBar"));
        var actionBar = Assert.IsType<Border>(editor.FindName("EditorActionBar"));
        var actionGrid = Assert.IsType<Grid>(editor.FindName("EditorActionGrid"));
        var deleteButton = Assert.IsType<Button>(editor.FindName("DeleteButton"));

        Assert.Equal("编辑任务", window.Title);
        Assert.Equal("编辑任务", Assert.IsType<TextBlock>(window.FindName("WindowTitleText")).Text);
        Assert.Same(model, window.DataContext);

        Set(editorModel, "Title", "断点往返后仍未保存的标题");
        Arrange(editor, 520, 640);
        Assert.Equal(Visibility.Collapsed, compactNavigation.Visibility);
        Assert.Equal("断点往返后仍未保存的标题", Get<string>(editorModel, "Title"));
        Assert.True(actionBar.ActualHeight > 0);
        Assert.Equal(1, Grid.GetRow(deleteButton));
        Assert.Equal(actionGrid.ColumnDefinitions.Count, Grid.GetColumnSpan(deleteButton));
        Assert.True(deleteButton.MinHeight >= 40);

        // 布局切换不再影响弹窗内容，草稿保留。
        Arrange(view, 1220, 780);
        Arrange(view, 760, 620);
        Assert.Equal("断点往返后仍未保存的标题", Get<string>(editorModel, "Title"));

        window.CloseWithoutPrompt();
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Task_editor_window_closes_after_save_and_stays_open_when_close_is_cancelled() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var dialogs = new Dialogs();
        var page = await CreateTaskPage(api, dialogs);
        await page.Controller.InitializeAsync();
        var model = (TasksViewModel)page.View.DataContext!;
        var editorModel = Get<object>(model, "Editor");

        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Assert.True(Get<bool>(model, "IsEditorOpen"));

        var window = new TaskEditorWindow(model)
        {
            Left = -4000,
            Top = -4000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        window.Resources.MergedDictionaries.Add(LoadTheme());
        Assert.Equal("新建任务", window.Title);
        window.Show();
        try
        {
            Assert.True(window.IsVisible);

            Set(editorModel, "Title", "未保存的弹窗标题");
            dialogs.Choice = UnsavedChoice.Cancel;
            window.Close();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.True(window.IsVisible);
            Assert.Equal(1, dialogs.UnsavedPrompts);
            Assert.True(Get<bool>(model, "IsEditorOpen"));

            dialogs.Choice = UnsavedChoice.Discard;
            window.Close();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(window.IsVisible);
            Assert.Equal(2, dialogs.UnsavedPrompts);
            Assert.False(Get<bool>(model, "IsEditorOpen"));

            // 保存成功后弹窗自动关闭，列表刷新后可在主视图看到刚保存的任务。
            await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
            var savedWindow = new TaskEditorWindow(model);
            savedWindow.Resources.MergedDictionaries.Add(LoadTheme());
            Assert.Equal("编辑任务", savedWindow.Title);
            Set(editorModel, "Title", "保存后关闭");
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.Equal(1, api.Updates);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
        }
        finally
        {
            window.CloseWithoutPrompt();
        }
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
    public Task Shell_sidebar_uses_the_1180_rail_and_1200_expand_hysteresis() => Sta.Run(async () =>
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

        ResizeShell(shell, 1220, 780);
        Assert.False(shell.IsSidebarCompact);
        Assert.Equal(190, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 1180, 780);
        Assert.False(shell.IsSidebarCompact);

        ResizeShell(shell, 1179, 780);
        Assert.True(shell.IsSidebarCompact);
        Assert.Equal(64, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);
        await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        shell.UpdateLayout();

        var navigationButtons = FindVisualChildren<Button>(Assert.IsType<ItemsControl>(shell.FindName("NavigationItems"))).ToArray();
        var navigationButton = Assert.Single(navigationButtons, button => Equals(button.ToolTip, "任务"));
        Assert.Equal("任务", navigationButton.ToolTip);
        Assert.Equal("任务", System.Windows.Automation.AutomationProperties.GetName(navigationButton));
        var navigationLabels = FindVisualChildren<TextBlock>(shell)
            .Where(text => text.Name == "NavigationLabel" && text.Text is "任务" or "已归档任务").ToArray();
        Assert.Equal(2, navigationLabels.Length);
        Assert.All(navigationLabels, text => Assert.Equal(Visibility.Collapsed, text.Visibility));

        ResizeShell(shell, 839, 620);
        Assert.True(shell.IsSidebarCompact);
        Assert.Equal(64, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 1199, 780);
        Assert.True(shell.IsSidebarCompact);

        ResizeShell(shell, 1200, 780);
        Assert.False(shell.IsSidebarCompact);
        Assert.Equal(190, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 760, 620);
        Assert.True(shell.IsSidebarCompact);
        Assert.Equal(64, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        await shell.DisposeAsync();
        shell.Close();
    });

    [Fact]
    public Task Sidebar_drag_resizes_with_limits_and_navigation_borders_remain_inside_the_sidebar() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var dialogs = new Dialogs();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);
        var shell = new ShellWindow(registry, dialogs) { ShowInTaskbar = false, ShowActivated = false };
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        try
        {
            await shell.InitializeAsync();
            shell.Show();
            ResizeShell(shell, 1220, 780);
            var column = Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn"));
            var handle = Assert.IsType<Thumb>(shell.FindName("SidebarResizeHandle"));
            var sidebar = Assert.IsType<Border>(shell.FindName("Sidebar"));
            var navigation = Assert.IsType<ItemsControl>(shell.FindName("NavigationItems"));
            void AssertInside()
            {
                shell.UpdateLayout();
                foreach (var button in FindVisualChildren<Button>(navigation))
                {
                    var position = button.TranslatePoint(new Point(), sidebar);
                    Assert.True(position.X >= 0);
                    Assert.True(position.X + button.ActualWidth <= sidebar.ActualWidth - 1 + 0.5);
                }
            }
            void Drag(double change, bool cancel = false)
            {
                handle.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                handle.RaiseEvent(new DragDeltaEventArgs(change, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                handle.RaiseEvent(new DragCompletedEventArgs(change, 0, cancel) { RoutedEvent = Thumb.DragCompletedEvent });
                shell.UpdateLayout();
            }
            // 拖拽起始宽度取自实际布局宽度，系统缩放下的像素取整可能带来半个逻辑像素内的偏差。
            void AssertSidebarWidth(double expected) =>
                Assert.InRange(column.Width.Value, expected - 0.5, expected + 0.5);
            AssertInside();
            Drag(70);
            AssertSidebarWidth(260);
            AssertInside();
            Drag(-1000);
            AssertSidebarWidth(160);
            AssertInside();
            Drag(1000);
            AssertSidebarWidth(320);
            AssertInside();
            Drag(-80, cancel: true);
            AssertSidebarWidth(320);
            ResizeShell(shell, 1100, 720);
            Assert.True(shell.IsSidebarCompact);
            AssertInside();
            Drag(150);
            Assert.False(shell.IsSidebarCompact);
            AssertSidebarWidth(214);
            AssertInside();
            ResizeShell(shell, 1179, 720);
            Assert.True(shell.IsSidebarCompact);
            ResizeShell(shell, 1220, 780);
            AssertSidebarWidth(214);
            AssertInside();
        }
        finally
        {
            await shell.DisposeAsync();
            shell.Close();
            await module.DisposeAsync();
        }
    });

    [Fact]
    public Task Shell_consumes_window_and_layout_settings_from_the_settings_api() => Sta.Run(async () =>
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

        ResizeShell(shell, 950, 700);
        Assert.False(shell.IsSidebarCompact);
        Assert.Equal(200, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 899, 700);
        Assert.True(shell.IsSidebarCompact);
        Assert.Equal(56, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 919, 700);
        Assert.True(shell.IsSidebarCompact);
        Assert.Equal(56, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

        ResizeShell(shell, 920, 700);
        Assert.False(shell.IsSidebarCompact);
        Assert.Equal(200, Assert.IsType<ColumnDefinition>(shell.FindName("SidebarColumn")).Width.Value);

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
        var window = new TaskEditorWindow(model);
        window.Resources.MergedDictionaries.Add(LoadTheme());
        var editor = Assert.IsType<TaskEditorView>(window.FindName("Editor"));
        var form = Assert.IsType<ScrollViewer>(editor.FindName("FormScrollViewer"));
        var actionBar = Assert.IsType<Border>(editor.FindName("EditorActionBar"));
        var notes = Assert.IsType<TextBox>(editor.FindName("NotesTextBox"));
        var toggle = Assert.IsType<Button>(editor.FindName("ToggleButton"));
        var reload = Assert.IsType<Button>(editor.FindName("ReloadButton"));
        var delete = Assert.IsType<Button>(editor.FindName("DeleteButton"));

        // 窄屏也不再切换到页内编辑器：列表保持可见，编辑器在独立弹窗中排版。
        Arrange(view, 560, 480);
        Assert.Equal(Visibility.Visible, list.Visibility);

        Arrange(editor, 560, 480);
        Assert.True(toggle.ActualWidth >= 96);
        Assert.True(toggle.ActualHeight >= 40);
        Assert.True(reload.ActualWidth >= 96);
        Assert.True(reload.ActualHeight >= 40);
        Assert.Equal(1, Grid.GetRow(delete));
        Assert.True(delete.ActualHeight >= 40);
        Assert.True(notes.ActualHeight >= 128);
        Assert.True(form.ExtentHeight >= form.ViewportHeight);
        Assert.True(actionBar.TranslatePoint(new Point(0, actionBar.ActualHeight), editor).Y <= editor.ActualHeight + 0.5);

        Arrange(view, 480, 480);
        Arrange(editor, 480, 480);
        Assert.Equal(Visibility.Visible, list.Visibility);
        Assert.True(toggle.ActualWidth >= 96);
        Assert.True(delete.ActualHeight >= 40);

        window.CloseWithoutPrompt();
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
        shell.Dispatcher.Invoke(() =>
        {
            typeof(ShellWindow)
                .GetMethod("UpdateSidebarLayout", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(shell, [width]);
        });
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
            var field = typeof(TasksView).GetField("_editorWindow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var window = Assert.IsType<TaskEditorWindow>(field.GetValue(view));
            var editor = Assert.IsType<TaskEditorView>(window.FindName("Editor"));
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
