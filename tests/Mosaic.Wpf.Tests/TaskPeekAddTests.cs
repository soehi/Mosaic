using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf;
using Mosaic.Tasks.Wpf.Internal;
using Mosaic.Shell.Wpf;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class TaskPeekAddTests
{
    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }
    private sealed class Dialogs : IUserDialogService
    {
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }
    private sealed class Api : ITasksApi
    {
        internal readonly List<TaskItemDto> Items = [];
        internal readonly List<CreateTaskRequest> Requests = [];
        internal Func<CreateTaskRequest, CancellationToken, Task<OperationResult<TaskItemDto>>> Create =
            (_, _) => throw new NotSupportedException("Create must not be called");
        internal Func<TaskQuery, CancellationToken, Task<OperationResult<IReadOnlyList<TaskItemDto>>>> Query =
            (_, _) => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([]));
        private IReadOnlyList<TaskItemDto>? _last;
        public async Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default)
        {
            var result = await Query(query, cancellationToken);
            if (result.IsSuccess) _last = result.Value;
            return result;
        }
        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Create(request, cancellationToken);
        }
        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(item => item.Id == id) is { } item
                ? OperationResult<TaskItemDto>.Success(item)
                : OperationResult<TaskItemDto>.Failure(new(ErrorCodes.NotFound, "missing")));
        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskCountsDto>.Success(new(_last?.Count ?? 0, _last?.Count(item => !item.IsCompleted) ?? 0)));
        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        internal Func<SetTaskCompletedRequest, CancellationToken, Task<OperationResult<TaskItemDto>>> Complete =
            (_, _) => throw new NotSupportedException("Complete must not be called");
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            Complete(request, cancellationToken);
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static Task Peek(string filter, Api api, Func<TaskPeekSession, Task> body) => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new(filter, 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            await body(new TaskPeekSession(session, api));
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    private sealed class TaskPeekSession(Mosaic.Presentation.Contracts.ICompanionViewSession session, Api api)
    {
        internal FrameworkElement View => session.View;
        internal Api Api => api;
        internal Mosaic.Presentation.Contracts.ICompanionViewSession Session => session;
    }

    [Fact]
    public Task Peek_add_row_expands_focuses_cancels_without_calls_and_hides_on_details()
    {
        var api = new Api();
        api.Items.Add(Item("详情任务"));
        api.Query = (_, _) => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([.. api.Items]));
        return Peek("All", api, async peek =>
        {
        var view = peek.View; var api = peek.Api;
        var addOpen = FindButton(view, "PeekAdd");
        Assert.Equal("PeekAdd", AutomationProperties.GetAutomationId(addOpen));
        Assert.Equal("添加任务", AutomationProperties.GetName(addOpen));
        Assert.Equal("添加任务", addOpen.ToolTip);
        var host = Host(view);
        try
        {
            Assert.True(addOpen.IsVisible);
            addOpen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
            await Drain(); view.UpdateLayout();
            var row = AddRow(view);
            var input = Input(view);
            var submit = FindButton(view, "PeekAddSubmit");
            var cancel = FindButton(view, "PeekAddCancel");
            Assert.Equal(Visibility.Visible, row.Visibility);
            Assert.True(input.IsKeyboardFocused, "展开后输入框应自动聚焦");
            Assert.Equal(Visibility.Visible, Placeholder(view).Visibility);
            Assert.Equal("新任务标题", Placeholder(view).Text);
            Assert.Equal("添加", submit.Content);
            Assert.Equal("取消", cancel.Content);
            Assert.False(submit.IsEnabled);
            input.Text = "   "; Assert.False(submit.IsEnabled);
            input.Text = "先写标题"; Assert.True(submit.IsEnabled);
            Assert.Equal(Visibility.Collapsed, Placeholder(view).Visibility);

            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(AddHost(view).Content);
            Assert.Equal(Visibility.Collapsed, row.Visibility);
            Assert.Equal(string.Empty, input.Text);
            Assert.Empty(api.Requests);

            addOpen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
            var reopened = Input(view);
            reopened.Text = "Esc 取消的任务";
            reopened.RaiseEvent(KeyDown(reopened, Key.Escape));
            Assert.Null(AddHost(view).Content);
            Assert.Equal(string.Empty, reopened.Text);
            Assert.Empty(api.Requests);

            // 列表页可见，进入详情后隐藏；返回列表恢复。
            NamedButton(view, "TaskCard").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain();
            Assert.False(addOpen.IsVisible);
            Assert.True(((Mosaic.Presentation.Contracts.ICompanionNavigation)peek.Session).TryGoBack());
            await Drain(); view.UpdateLayout();
            Assert.True(addOpen.IsVisible);
        }
        finally { host.Close(); }
        });
    }

    [Fact]
    public Task Peek_add_enter_submits_trimmed_title_reports_busy_and_focuses_new_row() => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var created = Item("写报告");
            var pending = new TaskCompletionSource<OperationResult<TaskItemDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queries = new List<TaskFilter>();
            var api = new Api { Create = (_, _) => pending.Task };
            api.Query = (query, _) =>
            {
                queries.Add(query.Filter);
                IReadOnlyList<TaskItemDto> items = query.Filter == TaskFilter.Completed ? [] : [.. api.Items];
                return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(items));
            };
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new("Completed", 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            var view = session.View; var host = Host(view);
            try
            {
                FindButton(view, "PeekAdd").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
                var input = Input(view); var submit = FindButton(view, "PeekAddSubmit");
                input.Text = "  写报告  ";
                input.RaiseEvent(KeyDown(input, Key.Enter));

                Assert.Single(api.Requests);
                Assert.Equal("写报告", api.Requests[0].Title);
                Assert.Equal(string.Empty, api.Requests[0].Notes);
                Assert.False(api.Requests[0].IsCompleted);
                Assert.False(input.IsEnabled);
                Assert.False(submit.IsEnabled);
                Assert.False(FindButton(view, "PeekAddCancel").IsEnabled);
                Assert.Equal("…", submit.Content);
                Assert.Equal("正在添加任务…", AutomationProperties.GetName(submit));

                api.Items.Add(created);
                pending.SetResult(OperationResult<TaskItemDto>.Success(created));
                await Drain(); view.UpdateLayout();

                Assert.Null(AddHost(view).Content);
                Assert.Equal(string.Empty, input.Text);
                Assert.Equal(TaskFilter.All, queries.Last());
                Assert.Contains("已添加任务", Texts(view));
                Assert.Single(api.Requests);
                var focused = Assert.IsType<Button>(Keyboard.FocusedElement);
                Assert.Equal("TaskCard", focused.Name);
                var row = Assert.IsType<TaskPeekRow>(focused.DataContext);
                Assert.Equal(created.Id, row.Id);
            }
            finally { host.Close(); }
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    [Fact]
    public Task Peek_add_keeps_open_filter_selected() => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var created = Item("保持未完成筛选");
            var queries = new List<TaskFilter>();
            var api = new Api();
            api.Create = (_, _) => Task.FromResult(OperationResult<TaskItemDto>.Success(created));
            api.Query = (query, _) =>
            {
                queries.Add(query.Filter);
                IReadOnlyList<TaskItemDto> items = query.Filter == TaskFilter.Completed ? [] : [.. api.Items];
                return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(items));
            };
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new("Open", 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            var view = session.View;
            FindButton(view, "PeekAdd").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
            api.Items.Add(created);
            Input(view).Text = "保持未完成筛选";
            FindButton(view, "PeekAddSubmit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(); view.UpdateLayout();
            Assert.Equal(TaskFilter.Open, queries.Last());
            Assert.Null(AddHost(view).Content);
            Assert.Contains("已添加任务", Texts(view));
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    [Fact]
    public Task Peek_add_failure_keeps_input_and_allows_retry() => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var created = Item("重试成功");
            var calls = 0;
            var api = new Api();
            api.Create = (_, _) => ++calls == 1
                ? Task.FromResult(OperationResult<TaskItemDto>.Failure(new(ErrorCodes.StorageUnavailable, "存储不可用")))
                : Task.FromResult(OperationResult<TaskItemDto>.Success(created));
            api.Query = (_, _) => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([.. api.Items]));
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new("All", 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            var view = session.View;
            FindButton(view, "PeekAdd").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
            var input = Input(view);
            input.Text = "  重试任务  ";
            FindButton(view, "PeekAddSubmit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(); view.UpdateLayout();

            Assert.Single(api.Requests);
            Assert.Equal("重试任务", api.Requests[0].Title);
            Assert.Equal(Visibility.Visible, AddRow(view).Visibility);
            Assert.Equal("  重试任务  ", input.Text);
            Assert.True(FindButton(view, "PeekAddSubmit").IsEnabled);
            Assert.Equal(Visibility.Visible, Element(view, "OperationFeedback").Visibility);
            Assert.Contains("本地存储暂时不可用，请重试。", Texts(view));

            api.Items.Add(created);
            FindButton(view, "PeekAddSubmit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Drain(); view.UpdateLayout();
            Assert.Equal(2, api.Requests.Count);
            Assert.Null(AddHost(view).Content);
            Assert.Contains("已添加任务", Texts(view));
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    [Fact]
    public Task Peek_add_row_does_not_start_a_detach_gesture() => Peek("All", new Api(), peek =>
    {
        var view = peek.View; var type = view.GetType();
        type.GetField("CanDetach", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, (Func<bool>)(() => true));
        FindButton(view, "PeekAdd").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
        var candidate = type.GetField("_candidate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var origin in new UIElement[] { AddRow(view), Input(view) })
        {
            origin.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseDownEvent });
            Assert.Null(candidate.GetValue(view));
        }
        return Task.CompletedTask;
    });

    [Fact]
    public Task Peek_add_localization_keys_exist_in_both_languages()
    {
        foreach (var english in new[] { false, true })
        {
            var dictionary = TaskLocalization.Dictionary(english);
            foreach (var key in new[]
            {
                "Tasks.Peek.Add", "Tasks.Peek.AddPlaceholder", "Tasks.Peek.AddSubmit",
                "Tasks.Peek.AddCancel", "Tasks.Peek.AddBusy", "Tasks.Peek.AddSuccess", "Tasks.Peek.AddFailed"
            })
                Assert.True(dictionary.Contains(key), $"{key} missing in {(english ? "en" : "zh")}");
        }
        return Task.CompletedTask;
    }

    [Fact]
    public Task Peek_completion_box_toggles_without_details_and_keeps_state_on_failure() => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var current = Item("点击方框");
            var requests = new List<SetTaskCompletedRequest>();
            var fail = true;
            var api = new Api();
            api.Query = (_, _) => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([current]));
            api.Complete = (request, _) =>
            {
                requests.Add(request);
                if (fail) return Task.FromResult(OperationResult<TaskItemDto>.Failure(new(ErrorCodes.StorageUnavailable, "不可用")));
                current = current with { IsCompleted = request.IsCompleted, Revision = request.ExpectedRevision + 1 };
                return Task.FromResult(OperationResult<TaskItemDto>.Success(current));
            };
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new("All", 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            var view = session.View; var host = Host(view);
            try
            {
                static System.Windows.Shapes.Path Mark(FrameworkElement view) =>
                    Descendants(view).OfType<System.Windows.Shapes.Path>().Single(path => path.Name == "CompletionMark");
                static TaskPeekRow Row(Button button) => Assert.IsType<TaskPeekRow>(button.DataContext);
                var button = FindButton(view, "PeekComplete");
                Assert.True(button.IsVisible);
                Assert.False(Row(button).IsCompleted);
                Assert.Equal(Visibility.Collapsed, Mark(button).Visibility);

                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Drain(); view.UpdateLayout();
                Assert.Single(requests);
                Assert.True(requests[0].IsCompleted);
                Assert.Equal(1, requests[0].ExpectedRevision);
                Assert.False(Row(FindButton(view, "PeekComplete")).IsCompleted);
                Assert.Equal(Visibility.Collapsed, Mark(FindButton(view, "PeekComplete")).Visibility);
                Assert.Equal(Visibility.Visible, Element(view, "OperationFeedback").Visibility);
                Assert.False(((ICompanionNavigation)session).TryGoBack());

                fail = false;
                FindButton(view, "PeekComplete").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Drain(); view.UpdateLayout();
                Assert.Equal(2, requests.Count);
                Assert.True(requests[1].IsCompleted);
                Assert.Equal(1, requests[1].ExpectedRevision);
                button = FindButton(view, "PeekComplete");
                Assert.True(Row(button).IsCompleted);
                Assert.Equal(Visibility.Visible, Mark(button).Visibility);
                Assert.Contains("恢复未完成", AutomationProperties.GetName(button));
                Assert.False(((ICompanionNavigation)session).TryGoBack());

                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Drain(); view.UpdateLayout();
                Assert.Equal(3, requests.Count);
                Assert.False(requests[2].IsCompleted);
                Assert.Equal(2, requests[2].ExpectedRevision);
                Assert.False(Row(FindButton(view, "PeekComplete")).IsCompleted);
                Assert.Equal(Visibility.Collapsed, Mark(FindButton(view, "PeekComplete")).Visibility);
                Assert.False(((ICompanionNavigation)session).TryGoBack());

                FindButton(view, "PeekComplete").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Drain(); view.UpdateLayout();
                Assert.Equal(4, requests.Count);
                Assert.True(requests[3].IsCompleted);
                Assert.Equal(3, requests[3].ExpectedRevision);
                Assert.True(Row(FindButton(view, "PeekComplete")).IsCompleted);
                Assert.Equal(Visibility.Visible, Mark(FindButton(view, "PeekComplete")).Visibility);
                Assert.False(((ICompanionNavigation)session).TryGoBack());
            }
            finally { host.Close(); }
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    [Fact]
    public Task Peek_header_add_entry_is_visible_and_enter_creates_task() => Sta.Run(async () =>
    {
        var oldLanguage = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var created = Item("头部添加");
            var api = new Api();
            api.Create = (_, _) => Task.FromResult(OperationResult<TaskItemDto>.Success(created));
            api.Query = (_, _) => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([.. api.Items]));
            await using var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
            await module.ActivateAsync();
            await using var session = module.CompanionFactory.Create(new("All", 12, "Theme", "Theme"));
            await session.InitializeAsync(); Texts(session.View);
            var view = session.View; var host = Host(view);
            try
            {
                var addOpen = FindButton(view, "PeekAdd");
                Assert.True(addOpen.IsVisible);
                addOpen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); view.UpdateLayout();
                var input = Input(view);
                input.Text = "  头部添加  ";
                api.Items.Add(created);
                input.RaiseEvent(KeyDown(input, Key.Enter));
                await Drain(); view.UpdateLayout();
                Assert.Single(api.Requests);
                Assert.Equal("头部添加", api.Requests[0].Title);
                Assert.Null(AddHost(view).Content);
                Assert.Contains("头部添加", Texts(view));
            }
            finally { host.Close(); }
        }
        finally { MosaicLocalizationManager.SetLanguage(oldLanguage); }
    });

    private static Window Host(FrameworkElement view)
    {
        var host = new Window { Content = view, Width = 380, Height = 560, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative) });
        host.Show(); host.Activate(); view.UpdateLayout();
        return host;
    }
    private static Button FindButton(FrameworkElement view, string automationId) =>
        Descendants(view).OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == automationId);
    private static Button NamedButton(FrameworkElement view, string name) =>
        Descendants(view).OfType<Button>().Single(button => button.Name == name);
    private static TextBox Input(FrameworkElement view) =>
        Descendants(view).OfType<TextBox>().Single(box => AutomationProperties.GetAutomationId(box) == "PeekAddTitle");
    private static FrameworkElement Element(FrameworkElement view, string name) => Assert.IsAssignableFrom<FrameworkElement>(view.FindName(name));
    private static ContentControl AddHost(FrameworkElement view) => Assert.IsAssignableFrom<ContentControl>(view.FindName("AddHost"));
    private static FrameworkElement AddRow(FrameworkElement view) => Assert.IsAssignableFrom<FrameworkElement>(
        Descendants(view).Single(element => AutomationProperties.GetAutomationId(element) == "PeekAddRow"));
    private static TextBlock Placeholder(FrameworkElement view) => Assert.IsAssignableFrom<TextBlock>(
        Descendants(view).Single(element => AutomationProperties.GetAutomationId(element) == "PeekAddPlaceholder"));
    private static KeyEventArgs KeyDown(UIElement element, Key key) =>
        new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element) ?? throw new InvalidOperationException("No presentation source"),
            0, key) { RoutedEvent = Keyboard.KeyDownEvent };
    private static TaskItemDto Item(string title, bool completed = false) =>
        new(Guid.NewGuid(), title, "", completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
    private static string[] Texts(FrameworkElement view)
    {
        view.Measure(new Size(380, 560)); view.Arrange(new Rect(0, 0, 380, 560)); view.UpdateLayout();
        return Descendants(view).OfType<TextBlock>().Select(text => text.Text).ToArray();
    }
    private static async Task Drain() { for (var i = 0; i < 8; i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
