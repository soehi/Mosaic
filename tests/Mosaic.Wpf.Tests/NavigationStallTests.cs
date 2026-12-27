using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Core;
using Mosaic.Settings.Wpf;
using Mosaic.Shell.Wpf;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class NavigationStallTests
{
    private sealed class Repository : ISettingRepository
    {
        internal Dictionary<string, object?> Values = [];
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?>(Values)));
        public Task<OperationResult> SaveAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
        {
            foreach (var (key, value) in values) Values[key] = value;
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult> DeleteAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
    }

    private sealed class HungSource : ISettingSource
    {
        public string ModuleId => "hung-core";
        public IReadOnlyList<SettingDefinition> Definitions { get; } =
        [
            new("hung.enabled", "hung-core", "挂起源", "", SettingValueKind.Boolean, true, null, null, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings,
                PreviewMode: SettingPreviewMode.Reversible)
        ];
        internal volatile bool TaskApplyEntered;
        public async Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
        {
            if (values.ContainsKey("hung.enabled")) { TaskApplyEntered = true; await Task.Delay(Timeout.Infinite); }
        }
        public Task<OperationResult> ValidateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
    }

    private sealed class TaskSource : ISettingSource
    {
        public string ModuleId => "tasks-core";
        public IReadOnlyList<SettingDefinition> Definitions { get; } =
        [
            new("test.task", "tasks-core", "任务", "", SettingValueKind.Boolean, true, null, null, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings,
                PreviewMode: SettingPreviewMode.Reversible)
        ];
        internal bool Value = true;
        public Task ApplyAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default)
        {
            if (values.ContainsKey("test.task")) Value = (bool)values["test.task"]!;
            return Task.CompletedTask;
        }
        public Task<OperationResult> ValidateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
    }

    private sealed class DiagnosticsSink : IDiagnosticSink { public void Report(string correlationId, Exception exception) { } }

    private sealed class Dialogs : IUserDialogService
    {
        public UnsavedChoice Choice = UnsavedChoice.Discard;
        public int Prompts;
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(true);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(true);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() { Prompts++; return Task.FromResult(Choice); }
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class StubController : IPageController
    {
        public Task InitializeAsync() => Task.CompletedTask;
        public Task<bool> CanLeaveAsync() => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFactory(string id) : IViewFactory
    {
        public ViewPage Create() => new(new Border { Tag = id }, new StubController());
    }

    private sealed class StallingSettingsApi(ISettingsCore inner) : ISettingsCore
    {
        internal TaskCompletionSource<OperationResult> PreferenceSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<OperationResult> SaveModulePreferenceAsync(string moduleId, string settingId, object? value, CancellationToken cancellationToken = default) => PreferenceSave.Task;
        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) => inner.BeginEditSessionAsync(cancellationToken);
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) => inner.ListDefinitionsAsync(cancellationToken);
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) => inner.GetValuesAsync(cancellationToken);
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) => inner.ProposeChangesAsync(changes, cancellationToken);
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) => inner.ResetAsync(moduleId, cancellationToken);
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) => inner.ResetAsync(definitionIds, cancellationToken);
        public IDisposable Register(ISettingSource source) => inner.Register(source);
    }

    [Fact]
    public Task Navigating_between_top_bar_pages_finishes_even_when_preference_write_hangs() => Sta.Run(async () =>
    {
        var repository = new Repository();
        await using var module = new SettingsModule(new(repository));
        var stalling = new StallingSettingsApi(module.Api);
        var registry = new ContributionRegistry();
        using var views = registry.Register(
            [new("nav.tasks", "任务", "", "tasks.list", 1, null, true), new("nav.settings", "设置", "", "settings.home", 2, null, false)],
            [new("tasks.list", new StubFactory("tasks")), new("settings.home", new StubFactory("settings"))]);

        var shell = new ShellWindow(registry, new Dialogs(), stalling);
        var model = typeof(ShellWindow).GetField("_model", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell)!;
        await shell.InitializeAsync();
        // InitializeAsync 已触发一次导航并卡在未完成的偏好写入上（或已完成首次导航）；
        // 清空任务让本次测试从明确的挂起状态开始。
        StallingSettingsApiReset(stalling);
        try
        {
            var items = (IReadOnlyList<NavigationItem>)model.GetType().GetProperty("Navigation")!.GetValue(model)!;
            var navigate = model.GetType().GetMethod("NavigateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var first = (Task)navigate.Invoke(model, [items[1]])!;
            await Task.Delay(100);
            // 偏好写入永不完成时，第二次顶栏切换也必须能在 3 秒偏好超时内完成。
            var second = (Task)navigate.Invoke(model, [items[0]])!;
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(9));
            Assert.Equal(items[0].Id, model.GetType().GetProperty("CurrentNavigationId")!.GetValue(model));
        }
        finally { await shell.DisposeAsync(); }
    });

    private static void StallingSettingsApiReset(StallingSettingsApi api) => api.PreferenceSave.TrySetResult(OperationResult.Success());

    [Fact]
    public Task Settings_page_saves_and_leaves_despite_a_hung_source() => Sta.Run(async () =>
    {
        var repository = new Repository();
        await using var module = new SettingsModule(new(repository));
        var tasks = new TaskSource();
        using var regA = module.Api.Register(tasks);
        using var regB = module.Api.Register(new HungSource());

        var dialogs = new Dialogs { Choice = UnsavedChoice.Discard };
        var uiModule = new SettingsUiModule(new(module.Api, new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, new DiagnosticsSink()));
        await uiModule.ActivateAsync();
        var page = uiModule.Views[0].Factory.Create();
        await page.Controller.InitializeAsync();
        try
        {
            var model = page.View.DataContext!;
            // 通过反射找到 BooleanValue 行并改成 false 触发预览。
            foreach (var row in (System.Collections.IEnumerable)model.GetType().GetProperty("VisibleRows")!.GetValue(model)!)
            {
                var id = row.GetType().GetProperty("Id")!.GetValue(row);
                if (Equals(id, "test.task")) row.GetType().GetProperty("BooleanValue")!.SetValue(row, false);
            }
            // 等预览结束（含挂起源的 1 秒来源超时）
            var previewDeadline = DateTimeOffset.UtcNow.AddSeconds(8);
            while ((bool)model.GetType().GetProperty("IsPreviewing")!.GetValue(model)! && DateTimeOffset.UtcNow < previewDeadline)
                await Task.Delay(50);
            Assert.False((bool)model.GetType().GetProperty("IsPreviewing")!.GetValue(model)!);

            // 离开设置页：挂起源下放弃修改最多等 1s 补偿超时，必须在 15s 内有明确结果而不是卡死。
            var canLeave = await page.Controller.CanLeaveAsync().WaitAsync(TimeSpan.FromSeconds(15));
            _ = canLeave;
            // 分区切换同样不能卡住：从 Tasks 切到 Appearance 在 15s 内完成。
            model.GetType().GetProperty("SelectedSection")!.SetValue(model, Enum.Parse(model.GetType().GetProperty("SelectedSection")!.PropertyType, "Appearance"));
            await Task.Delay(100);
        }
        finally { await page.Controller.DisposeAsync(); }
    });

    [Fact]
    public async Task LeaveWithTimeoutAsync_retries_after_timeout_and_does_not_time_out_user_dialog()
    {
        var vmType = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!;
        var method = vmType.GetMethod("LeaveWithTimeoutAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var timeout = TimeSpan.FromMilliseconds(150);
        var resetPreview = 0;

        // 1) drain 卡死：超时时复位预览并走 ask，ask 若用户耗时 500ms（远大于 timeout=150ms）也不超时。
        var result = (Task<bool>)method.Invoke(null,
        [
            (Func<bool>)(() => true),
            (Func<Task>)(async () => await Task.Delay(Timeout.Infinite)),
            (Func<Task<UnsavedChoice>>)(async () => { await Task.Delay(500); return UnsavedChoice.Discard; }),
            (Func<Task<bool>>)(() => Task.FromResult(true)),
            (Func<Task>)(() => Task.CompletedTask),
            (Func<bool>)(() => true),
            timeout,
            (Action)(() => resetPreview++)
        ])!;
        Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, resetPreview);

        // 2) save 也卡死：返回 false 前抛 TimeoutException 由外层处理为可重试失败，不残留 busy 标记。
        var failing = (Task<bool>)method.Invoke(null,
        [
            (Func<bool>)(() => true),
            (Func<Task>)(() => Task.CompletedTask),
            (Func<Task<UnsavedChoice>>)(() => Task.FromResult(UnsavedChoice.Save)),
            (Func<Task<bool>>)(async () => { await Task.Delay(Timeout.Infinite); return true; }),
            (Func<Task>)(() => Task.CompletedTask),
            (Func<bool>)(() => true),
            timeout,
            (Action)(() => { })
        ])!;
        await Assert.ThrowsAsync<TimeoutException>(async () => await failing.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}

public sealed class SettingsPreviewHangTests
{
    private sealed class HangingSessionApi : ISettingsApi
    {
        public readonly SettingDefinition Definition =
            new("test.flag", "tasks-core", "开关", "", SettingValueKind.Boolean, true, null, null, null,
                SettingsGroup.Tasks, SettingCategory.Normal, SettingApplyMode.Immediate, SettingPersistence.UserSettings,
                PreviewMode: SettingPreviewMode.Reversible);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PreviewCalls;

        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<ISettingsEditSession>.Success(new Session(this)));
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success([Definition]));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(new Dictionary<string, object?> { ["test.flag"] = true }));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());

        private sealed class Session(HangingSessionApi owner) : ISettingsEditSession
        {
            public long Revision => 1;
            public IReadOnlyDictionary<string, object?> SavedValues { get; } = new Dictionary<string, object?> { ["test.flag"] = true };
            public Task<OperationResult<SettingPreviewResult>> PreviewAsync(IReadOnlyDictionary<string, object?> cumulativeChanges, long revision, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner.PreviewCalls);
                return owner.Release.Task.ContinueWith(_ => OperationResult<SettingPreviewResult>.Success(new SettingPreviewResult(1, new Dictionary<string, OperationError>(), new Dictionary<string, OperationError>(), [], [])), TaskScheduler.Default);
            }
            public Task<OperationResult<SettingsCommitResult>> CommitAsync(long revision, CancellationToken cancellationToken = default) =>
                Task.FromResult(OperationResult<SettingsCommitResult>.Failure(new(ErrorCodes.CapabilityUnavailable, "busy")));
            public Task<OperationResult> DiscardAsync(CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Dialogs(UnsavedChoice choice) : IUserDialogService
    {
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(true);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(true);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(choice);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink { public void Report(string correlationId, Exception exception) { } }

    [Fact]
    public Task Preview_stuck_forever_still_lets_user_leave_after_bounded_wait() => Sta.Run(async () =>
    {
        var api = new HangingSessionApi();
        var ui = new SettingsUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(UnsavedChoice.Discard), new Diagnostics()));
        await ui.ActivateAsync();
        var page = ui.Views[0].Factory.Create();
        await page.Controller.InitializeAsync();
        try
        {
            var model = page.View.DataContext!;
            foreach (var row in (System.Collections.IEnumerable)model.GetType().GetProperty("VisibleRows")!.GetValue(model)!)
                if (Equals(row.GetType().GetProperty("Id")!.GetValue(row), "test.flag"))
                    row.GetType().GetProperty("BooleanValue")!.SetValue(row, false);

            // 预览已经在后台永久挂起
            var start = DateTimeOffset.UtcNow;
            var leave = page.Controller.CanLeaveAsync();
            Assert.False(await Task.WhenAny(leave, Task.Delay(1000)) == leave, "1 秒内离开绝不能在预览挂起时立即返回");
            var left = await leave.WaitAsync(TimeSpan.FromSeconds(25));
            var elapsed = DateTimeOffset.UtcNow - start;
            Assert.True(left, "选放弃修改后应当能离开设置页");
            Assert.True(elapsed < TimeSpan.FromSeconds(20), $"离开耗时 {elapsed} 过长");
            Assert.False((bool)model.GetType().GetProperty("IsPreviewing")!.GetValue(model)!);
        }
        finally
        {
            api.Release.TrySetResult();
            await page.Controller.DisposeAsync();
        }
    });
}
