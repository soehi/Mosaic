using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf;
using Mosaic.Tasks.Wpf.Internal;
using Mosaic.Tasks.Wpf.Views;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class TasksConnectionBannerTests
{
    [Theory]
    [InlineData("SYNC_NETWORK", TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData("AUTH_NETWORK_UNAVAILABLE", TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData("network.unavailable", TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData("SYNC_TIMEOUT", TasksConnectionFailureReason.RequestTimeout)]
    [InlineData("request.timeout", TasksConnectionFailureReason.RequestTimeout)]
    [InlineData("SYNC_SERVER_ERROR", TasksConnectionFailureReason.ServerUnavailable)]
    [InlineData("SERVER_ERROR", TasksConnectionFailureReason.ServerUnavailable)]
    public void Transport_failures_map_to_disconnected(string code, TasksConnectionFailureReason expected)
    {
        Assert.Equal(expected, TasksConnectionStatusMapper.Classify(code));
        var status = TasksConnectionStatusMapper.Evaluate(true, code, null);
        Assert.True(status.IsDisconnected);
        Assert.Equal(expected, status.Reason);
    }

    [Theory]
    [InlineData("SYNC_CONFLICT")]
    [InlineData("sync.attachment_quota_exceeded")]
    [InlineData("AUTH_TOKEN_INVALID")]
    [InlineData("TOKEN_EXPIRED")]
    [InlineData("SYNC_CANCELED")]
    [InlineData("AUTH_SERVER_UNTRUSTED")]
    public void Non_transport_failures_stay_connected(string code)
    {
        Assert.Null(TasksConnectionStatusMapper.Classify(code));
        Assert.False(TasksConnectionStatusMapper.Evaluate(true, code, null).IsDisconnected);
    }

    [Fact]
    public void Signed_out_and_successful_status_are_connected()
    {
        var lastSuccess = DateTimeOffset.UtcNow.AddMinutes(-5);
        Assert.False(TasksConnectionStatusMapper.Evaluate(false, "SYNC_NETWORK", lastSuccess).IsDisconnected);
        var success = TasksConnectionStatusMapper.Evaluate(true, null, lastSuccess);
        Assert.False(success.IsDisconnected);
        Assert.Equal(lastSuccess, success.LastSuccessAtUtc);
        Assert.False(TasksConnectionStatusMapper.Evaluate(true, "", lastSuccess).IsDisconnected);
    }

    [Theory]
    [InlineData(false, "SYNC_NETWORK", false)]
    [InlineData(true, "SYNC_NETWORK", true)]
    [InlineData(true, "SYNC_TIMEOUT", true)]
    [InlineData(true, "SYNC_SERVER_ERROR", true)]
    [InlineData(true, null, false)]
    public void Evaluate_combines_sign_in_gate_and_transport_errors(bool signedIn, string? code, bool expected)
    {
        Assert.Equal(expected, TasksConnectionStatusMapper.Evaluate(signedIn, code, null).IsDisconnected);
    }

    [Fact]
    public Task Signed_out_keeps_banner_hidden() => Sta.Run(async () =>
    {
        var status = new Status
        {
            Current = TasksConnectionStatusMapper.Evaluate(false, "SYNC_NETWORK", null)
        };
        await using var model = CreateModel(status);
        await model.InitializeAsync();

        Assert.Equal(1, status.RefreshCount);
        Assert.False(model.ConnectionBannerVisible);
        Assert.Equal("", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task Successful_connection_hides_banner() => Sta.Run(async () =>
    {
        var status = new Status
        {
            Current = TasksConnectionStatus.Connected(DateTimeOffset.UtcNow.AddMinutes(-1))
        };
        await using var model = CreateModel(status);
        await model.InitializeAsync();

        Assert.False(model.ConnectionBannerVisible);
        Assert.Equal("", model.ConnectionBannerTitle);
        Assert.Equal("", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task Disconnected_status_shows_reason_and_last_success() => Sta.Run(async () =>
    {
        var lastSuccess = new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);
        var status = new Status
        {
            Current = TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.NetworkUnavailable, lastSuccess)
        };
        await using var model = CreateModel(status);
        await model.InitializeAsync();

        Assert.True(model.ConnectionBannerVisible);
        Assert.Equal("服务器未连接", model.ConnectionBannerTitle);
        Assert.Contains("网络不可用", model.ConnectionBannerDetail);
        Assert.Contains("最近成功同步", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task Disconnected_without_last_success_reports_no_previous_sync() => Sta.Run(async () =>
    {
        var status = new Status
        {
            Current = TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.RequestTimeout)
        };
        await using var model = CreateModel(status);
        await model.InitializeAsync();

        Assert.True(model.ConnectionBannerVisible);
        Assert.Contains("请求超时", model.ConnectionBannerDetail);
        Assert.Contains("尚未成功同步", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task State_changed_updates_and_restores_the_banner() => Sta.Run(async () =>
    {
        var status = new Status { Current = TasksConnectionStatus.Connected() };
        await using var model = CreateModel(status);
        await model.InitializeAsync();
        Assert.False(model.ConnectionBannerVisible);

        status.Set(TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.ServerUnavailable, null));
        Assert.True(model.ConnectionBannerVisible);
        Assert.Contains("服务器不可用", model.ConnectionBannerDetail);

        status.Set(TasksConnectionStatus.Connected(DateTimeOffset.UtcNow));
        Assert.False(model.ConnectionBannerVisible);
        Assert.Equal("", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task Retry_command_uses_sync_refresh_and_reloads() => Sta.Run(async () =>
    {
        var status = new Status
        {
            Current = TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.NetworkUnavailable)
        };
        await using var model = CreateModel(status);
        await model.InitializeAsync();

        await model.RetryConnectionCommand.ExecuteAsync(null);

        Assert.Equal(1, status.RetryCount);
        Assert.True(status.RefreshCount >= 2);
        Assert.True(model.ConnectionBannerVisible);
    });

    [Fact]
    public Task Disposing_unsubscribes_status_updates() => Sta.Run(async () =>
    {
        var status = new Status { Current = TasksConnectionStatus.Connected() };
        var model = CreateModel(status);
        await model.InitializeAsync();
        await model.DisposeAsync();

        status.Set(TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.NetworkUnavailable));
        Assert.False(model.ConnectionBannerVisible);
        Assert.Equal("", model.ConnectionBannerDetail);
    });

    [Fact]
    public Task Banner_renders_reason_and_retry_in_the_default_page() => Sta.Run(async () =>
    {
        var previous = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var status = new Status
            {
                Current = TasksConnectionStatus.Disconnected(
                    TasksConnectionFailureReason.NetworkUnavailable,
                    new DateTimeOffset(2026, 12, 11, 9, 30, 0, TimeSpan.Zero))
            };
            await using var module = new TasksUiModule(new(
                new Api(),
                new UiDispatcher(Dispatcher.CurrentDispatcher),
                new Dialogs(),
                new Diagnostics(),
                ConnectionStatus: status));
            await module.ActivateAsync();
            var page = Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
            var view = Assert.IsType<TasksView>(page.View);
            await page.Controller.InitializeAsync();
            Flush(view);

            var banner = Assert.IsType<Border>(view.FindName("ConnectionBanner"));
            var title = Assert.IsType<TextBlock>(view.FindName("ConnectionBannerTitle"));
            var detail = Assert.IsType<TextBlock>(view.FindName("ConnectionBannerDetail"));
            var retry = Assert.IsType<Button>(view.FindName("ConnectionRetryButton"));

            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal("服务器未连接", title.Text);
            Assert.Contains("网络不可用", detail.Text);
            Assert.Contains("最近成功同步", detail.Text);
            Assert.Equal(TextWrapping.Wrap, detail.TextWrapping);
            Assert.Equal("服务器未连接", AutomationProperties.GetName(banner));
            Assert.Equal("重试", retry.Content);
            Assert.Equal("重试", AutomationProperties.GetName(retry));

            var model = Assert.IsType<TasksViewModel>(view.DataContext);
            await ((IAsyncRelayCommand)retry.Command).ExecuteAsync(null);
            Assert.Equal(1, status.RetryCount);
            Assert.True(status.RefreshCount >= 2);

            Arrange(view, 360, 700);
            Assert.True(banner.ActualWidth <= view.ActualWidth + 0.5);
            Assert.True(detail.ActualWidth <= banner.ActualWidth + 0.5);
            var retryRight = retry.TranslatePoint(new Point(retry.ActualWidth, 0), view).X;
            Assert.True(retryRight <= view.ActualWidth + 0.5);

            status.Set(TasksConnectionStatus.Connected(DateTimeOffset.UtcNow));
            Flush(view);
            Assert.Equal(Visibility.Collapsed, banner.Visibility);
            Assert.False(model.ConnectionBannerVisible);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previous);
        }
    });

    [Fact]
    public Task Banner_text_refreshes_when_language_changes_while_visible() => Sta.Run(async () =>
    {
        var previous = MosaicLocalizationManager.Current;
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        try
        {
            var status = new Status
            {
                Current = TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.RequestTimeout)
            };
            await using var module = new TasksUiModule(new(
                new Api(),
                new UiDispatcher(Dispatcher.CurrentDispatcher),
                new Dialogs(),
                new Diagnostics(),
                ConnectionStatus: status));
            await module.ActivateAsync();
            var page = Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
            var view = Assert.IsType<TasksView>(page.View);
            await page.Controller.InitializeAsync();
            Flush(view);

            var banner = Assert.IsType<Border>(view.FindName("ConnectionBanner"));
            var title = Assert.IsType<TextBlock>(view.FindName("ConnectionBannerTitle"));
            var detail = Assert.IsType<TextBlock>(view.FindName("ConnectionBannerDetail"));
            var retry = Assert.IsType<Button>(view.FindName("ConnectionRetryButton"));

            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal("服务器未连接", title.Text);
            Assert.Contains("请求超时", detail.Text);
            Assert.Contains("尚未成功同步", detail.Text);
            Assert.Equal("重试", retry.Content);

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);
            Flush(view);

            Assert.Equal(Visibility.Visible, banner.Visibility);
            Assert.Equal("Server not connected", title.Text);
            Assert.Contains("Request timed out", detail.Text);
            Assert.Contains("No successful sync yet", detail.Text);
            Assert.Equal("Retry", retry.Content);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previous);
        }
    });

    private static TasksViewModel CreateModel(ITasksConnectionStatus? status) =>
        new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(),
            settings: null, settingsTarget: null, changes: null, archivedOnly: false, attachments: null,
            connectionStatus: status);

    private static void Flush(UIElement view)
    {
        view.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        view.UpdateLayout();
    }

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private sealed class Status : ITasksConnectionStatus
    {
        public int RefreshCount { get; private set; }
        public int RetryCount { get; private set; }
        public TasksConnectionStatus Current { get; set; } = TasksConnectionStatus.Connected();
        public event EventHandler? Changed;

        public Task RefreshAsync(CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return Task.CompletedTask;
        }

        public Task RetryAsync(CancellationToken cancellationToken = default)
        {
            RetryCount++;
            // 与 SyncConnectionStatusSource.RetryAsync 一致：同步后立即刷新一次状态。
            RefreshCount++;
            return Task.CompletedTask;
        }

        public void Set(TasksConnectionStatus status)
        {
            Current = status;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class Api : ITasksApi
    {
        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([]));

        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskCountsDto>.Success(new(0, 0)));

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskConstraintsDto>.Success(new(200, 20_000, true, false, 1, 50, 10)));
    }

    private sealed class Dialogs : IUserDialogService
    {
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(true);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(true);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Discard);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }
}
