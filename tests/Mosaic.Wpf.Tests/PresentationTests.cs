using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Core;
using Mosaic.Settings.Contracts;
using Mosaic.Settings.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf;
using Mosaic.Tasks.Wpf.Internal;
using Mosaic.Tasks.Wpf.Views;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class PresentationTests
{
    private sealed class Dialogs : IUserDialogService
    {
        internal UnsavedChoice Choice = UnsavedChoice.Cancel;
        internal bool Delete = false;
        internal int UnsavedPrompts;
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(Delete);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(Delete);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() { UnsavedPrompts++; return Task.FromResult(Choice); }
        public Task ShowErrorAsync(string message) { LastError = message; return Task.CompletedTask; }
        internal string? LastError;
    }
    private sealed class Api : ITasksApi
    {
        internal Func<TaskQuery, Task<OperationResult<IReadOnlyList<TaskItemDto>>>> Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([]));
        internal OperationError? SaveError;
        internal int Gets;
        internal int Lists;
        internal int Creates;
        internal int Updates;
        internal int Deletes;
        internal Func<CreateTaskRequest, Task<OperationResult<TaskItemDto>>>? Creator;
        // Get 替身按 id 回查最近一次 List 结果：与真实服务行为一致，避免与 Query 各回一份。
        internal TaskItemDto Item = new(Guid.NewGuid(), "Existing", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        private IReadOnlyList<TaskItemDto>? _lastList;
        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default) { Creates++; return Creator?.Invoke(request) ?? Task.FromResult(SaveError is null ? OperationResult<TaskItemDto>.Success(Item with { Title = request.Title, Notes = request.Notes, PlannedDateUtc = request.PlannedDateUtc }) : OperationResult<TaskItemDto>.Failure(SaveError)); }
        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Gets++;
            var match = _lastList?.FirstOrDefault(task => task.Id == id);
            return Task.FromResult(match is { } dto
                ? OperationResult<TaskItemDto>.Success(dto)
                : OperationResult<TaskItemDto>.Success(Item));
        }
        public async Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default)
        {
            Lists++;
            var result = await Query(query);
            if (result.IsSuccess) _lastList = result.Value;
            return result;
        }
        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) { Updates++; return Task.FromResult(SaveError is null ? OperationResult<TaskItemDto>.Success(Item with { Title = request.Title, Revision = request.ExpectedRevision + 1 }) : OperationResult<TaskItemDto>.Failure(SaveError)); }
        internal Func<SetTaskCompletedRequest, Task<OperationResult<TaskItemDto>>>? Complete;
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            Complete?.Invoke(request) ?? Task.FromResult(OperationResult<TaskItemDto>.Success(Item with { IsCompleted = request.IsCompleted }));
        internal Func<SetTaskArchivedRequest, Task<OperationResult<TaskItemDto>>>? Archive;
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) => Archive?.Invoke(request) ?? throw new NotSupportedException();
        // 批量删除的部分失败场景需要按 Id 决定每条的结果，这里留一个可选钩子。
        internal Func<DeleteTaskRequest, OperationResult>? DeleteResult;
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) { Deletes++; return Task.FromResult(DeleteResult?.Invoke(request) ?? OperationResult.Success()); }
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
    private sealed class AttachmentApi : ITaskAttachmentApi
    {
        internal int Adds;
        // R2-3：注入附件落库失败，验证保存时失败明细不被吞、暂存项不丢。
        internal OperationError? AddError;
        // 附件服务返回的是任务本体快照；用真实标题回显，避免刷新后误判为脏。
        internal string TaskTitle = "Attachment task";
        internal List<TaskAttachmentDto> Items { get; } = [];
        public Task<OperationResult<IReadOnlyList<TaskAttachmentDto>>> ListAsync(Guid taskId, CancellationToken cancellationToken = default) =>
            Task.FromResult<OperationResult<IReadOnlyList<TaskAttachmentDto>>>(OperationResult<IReadOnlyList<TaskAttachmentDto>>.Success(Items.ToArray()));
        public Task<OperationResult<Stream>> OpenReadAsync(Guid taskId, Guid attachmentId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> AddAsync(AddTaskAttachmentRequest request, CancellationToken cancellationToken = default)
        {
            if (AddError is { } error) return Task.FromResult(OperationResult<TaskItemDto>.Failure(error));
            Adds++;
            Items.Add(new TaskAttachmentDto(Guid.NewGuid(), request.TaskId, Path.GetFileName(request.SourcePath), 4, DateTimeOffset.UtcNow));
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(
                new TaskItemDto(request.TaskId, TaskTitle, "", false, now, now, request.ExpectedRevision + 1)));
        }
        public Task<OperationResult<TaskItemDto>> ExportAsync(ExportTaskAttachmentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> RemoveAsync(RemoveTaskAttachmentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        internal List<(string CorrelationId, Exception Exception)> Reports { get; } = [];
        public void Report(string correlationId, Exception exception) => Reports.Add((correlationId, exception));
    }
    private sealed class SettingsCore : ISettingsCore
    {
        internal Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
        internal List<(string ModuleId, string SettingId, object? Value)> Preferences { get; } = [];
        public List<ISettingSource> Sources { get; } = [];
        public Task<OperationResult> SaveModulePreferenceAsync(string moduleId, string settingId, object? value,
            CancellationToken cancellationToken = default)
        {
            Preferences.Add((moduleId, settingId, value));
            Values[settingId] = value;
            return Task.FromResult(OperationResult.Success());
        }
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success([]));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(Values));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
            IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(new Dictionary<string, OperationError>()));
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public IDisposable Register(ISettingSource source)
        {
            Sources.Add(source);
            return new Registration(() => Sources.Remove(source));
        }
        private sealed class Registration(Action onDispose) : IDisposable
        {
            private int _disposed;
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) onDispose(); }
        }
    }
    private sealed class SettingsApi : ISettingsApi
    {
        public Task<OperationResult<ISettingsEditSession>> BeginEditSessionAsync(CancellationToken cancellationToken = default) => TestSettingsSession.OpenAsync(this);
        public List<IReadOnlyDictionary<string, object?>> SaveCalls { get; } = [];
        public IReadOnlyList<SettingDefinition> Definitions { get; init; } = [];
        public IReadOnlyDictionary<string, object?>? Values { get; init; }
        public IReadOnlyDictionary<string, OperationError>? ProposedErrors { get; init; }
        public Task<OperationResult<IReadOnlyList<SettingDefinition>>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<SettingDefinition>>.Success(Definitions));
        public Task<OperationResult<IReadOnlyDictionary<string, object?>>> GetValuesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyDictionary<string, object?>>.Success(
                Values ?? Definitions.ToDictionary(item => item.Id, item => item.DefaultValue, StringComparer.Ordinal)));
        public Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> ProposeChangesAsync(
            IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken = default) =>
            RecordChanges(changes);
        private Task<OperationResult<IReadOnlyDictionary<string, OperationError>>> RecordChanges(IReadOnlyDictionary<string, object?> changes)
        {
            SaveCalls.Add(changes);
            return Task.FromResult(OperationResult<IReadOnlyDictionary<string, OperationError>>.Success(
                ProposedErrors ?? new Dictionary<string, OperationError>()));
        }
        public Task<OperationResult> ResetAsync(string? moduleId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Success());
        public List<IReadOnlyList<string>> ResetCalls { get; } = [];
        public Task<OperationResult> ResetAsync(IReadOnlyList<string> definitionIds, CancellationToken cancellationToken = default)
        {
            ResetCalls.Add(definitionIds);
            return Task.FromResult(OperationResult.Success());
        }
    }
    private static object CreateSettingsViewModel(ISettingsApi api, Dialogs dialogs)
    {
        var type = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!;
        return Activator.CreateInstance(type, api, dialogs)!;
    }
    private static Task Initialize(object model) => (Task)model.GetType().GetMethod("InitializeAsync")!.Invoke(model, null)!;
    private static void SetProperty(object model, string property, object value) => model.GetType().GetProperty(property)!.SetValue(model, value);
    private static IList VisibleRows(object model) => (IList)model.GetType().GetProperty("VisibleRows")!.GetValue(model)!;
    private static IList<string> RowIds(object model) => VisibleRows(model).Cast<object>().Select(row => (string)row.GetType().GetProperty("Id")!.GetValue(row)!).ToList();
    // 只暴露订阅回调，便于测试手动触发后台变更刷新。
    private sealed class Changes : ITaskChangeSource
    {
        internal Action<TaskChange>? Observer;
        public IDisposable Subscribe(Action<TaskChange> observer)
        {
            Observer = observer;
            return new Unsubscriber();
        }
        private sealed class Unsubscriber : IDisposable { public void Dispose() { } }
    }
    private static T Get<T>(object model, string property) => (T)model.GetType().GetProperty(property)!.GetValue(model)!;
    private static void Set(object model, string property, object value) => model.GetType().GetProperty(property)!.SetValue(model, value);
    private static IReadOnlyList<object> Items(object model) => ((IEnumerable)Get<object>(model, "Items")).Cast<object>().ToArray();
    private static async Task<ViewPage> Page(Api api, Dialogs dialogs, Diagnostics? diagnostics = null,
        ITaskAttachmentApi? attachments = null, ITaskChangeSource? changes = null)
    {
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), dialogs, diagnostics ?? new Diagnostics(),
            Attachments: attachments, Changes: changes));
        Assert.Empty(module.Views); await module.ActivateAsync();
        return Assert.Single(module.Views, view => view.Id == "tasks.list").Factory.Create();
    }
    [Fact]
    public Task Leaving_during_save_waits_and_duplicate_submission_is_disabled() => Sta.Run(async () =>
    {
        // The assertion below checks the Chinese busy text, so pin the UI culture instead of inheriting
        // whatever DOTNET_CLI_UI_LANGUAGE or a neighbouring test left behind.
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var pending = new TaskCompletionSource<OperationResult<TaskItemDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { Creator = _ => pending.Task };
        var page = await Page(api, new()); var model = page.View.DataContext;
        Set(Get<object>(model, "Editor"), "Title", "draft");
        var command = Get<IAsyncRelayCommand>(model, "SaveCommand");
        var save = command.ExecuteAsync(null);
        Assert.False(command.CanExecute(null));
        Assert.False(Get<bool>(model, "CanEdit"));
        Assert.True(Get<bool>(model, "IsBusy"));
        Assert.Equal("正在保存任务…", Get<string>(model, "BusyFeedback"));
        var leave = page.Controller.CanLeaveAsync(); Assert.False(leave.IsCompleted);
        pending.SetResult(OperationResult<TaskItemDto>.Success(api.Item with { Title = "draft" }));
        await save; Assert.True(await leave); Assert.Equal(1, api.Creates);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Save_failure_preserves_input_and_guard_blocks_exit_until_save_succeeds() => Sta.Run(async () =>
    {
        var api = new Api { SaveError = new(ErrorCodes.ValidationFailed, "Title is required", "Title") }; var dialogs = new Dialogs { Choice = UnsavedChoice.Save };
        var page = await Page(api, dialogs); await page.Controller.InitializeAsync();
        var model = page.View.DataContext; var editor = Get<object>(model, "Editor");
        Set(editor, "Title", "draft");
        Assert.False(await page.Controller.CanLeaveAsync());
        Assert.Equal("draft", Get<string>(editor, "Title")); Assert.Equal("Title is required", Get<string>(editor, "TitleError"));
        api.SaveError = null; Assert.True(await page.Controller.CanLeaveAsync());
        Assert.False(Get<bool>(editor, "IsDirty")); Assert.Equal(2, api.Creates);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Conflict_preserves_editor_and_cancelled_delete_does_not_write() => Sta.Run(async () =>
    {
        var api = new Api(); var dialogs = new Dialogs(); var page = await Page(api, dialogs);
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "SelectCommand").ExecuteAsync(api.Item);
        var editor = Get<object>(model, "Editor"); Set(editor, "Title", "my changes");
        api.SaveError = new(ErrorCodes.Conflict, "Reload required");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal("my changes", Get<string>(editor, "Title")); Assert.True(Get<bool>(model, "HasConflict"));
        Assert.False(await page.Controller.CanLeaveAsync());
        await Get<IAsyncRelayCommand>(model, "DeleteCommand").ExecuteAsync(null); Assert.Equal(0, api.Deletes);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Version_history_entry_no_longer_exists_on_the_view_model() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;

        // N21：任务版本历史整块移除，视图模型不再暴露历史入口或状态。
        Assert.Null(model.GetType().GetProperty("HasVersionService"));
        Assert.Null(model.GetType().GetProperty("ReadHistoryCommand"));
        Assert.Null(model.GetType().GetProperty("HistoryVersion"));
        Assert.Null(model.GetType().GetProperty("HistoryText"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Saving_new_task_flushes_each_pending_attachment_once() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var attachments = new AttachmentApi();
        var page = await Page(api, new(), attachments: attachments);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        var editor = (TaskEditorViewModel)Get<object>(model, "Editor");
        var first = Path.GetTempFileName();
        var second = Path.GetTempFileName();
        try
        {
            await editor.AddAttachmentsAsync([first, second]);
            Assert.Equal(2, editor.PendingAttachments.Count);
            editor.Title = "带附件";
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.Empty(editor.PendingAttachments);
            Assert.Equal(2, attachments.Adds);
            Assert.Equal(2, editor.Attachments.Count);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Pending_attachment_counts_as_unsaved_and_leave_follows_the_three_way_choice() => Sta.Run(async () =>
    {
        // N38 缺陷①：只有待添加附件（标题/备注未改）也属于未保存内容，离开守卫必须弹三键并按其选择走完。
        var api = new Api();
        var dialogs = new Dialogs { Choice = UnsavedChoice.Cancel };
        var attachments = new AttachmentApi();
        var page = await Page(api, dialogs, attachments: attachments);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        var editor = (TaskEditorViewModel)Get<object>(model, "Editor");
        var sample = Path.GetTempFileName();
        try
        {
            await editor.AddAttachmentsAsync([sample]);
            Assert.Single(editor.PendingAttachments);
            // 待添加附件必须让编辑器呈未保存态（修复前 IsDirty 只看标题/备注，这里为 false）。
            Assert.True(editor.IsDirty);
            // 取消：弹一次三键对话框后留在应用，待添加附件保持不变。
            Assert.False(await page.Controller.CanLeaveAsync());
            Assert.Equal(1, dialogs.UnsavedPrompts);
            Assert.Single(editor.PendingAttachments);
            // 保存：显式保存后附件随任务落库，编辑器回到未修改态。
            editor.Title = "N38 待添加附件";
            dialogs.Choice = UnsavedChoice.Save;
            Assert.True(await page.Controller.CanLeaveAsync());
            Assert.Equal(1, api.Creates);
            Assert.Equal(1, attachments.Adds);
            Assert.Empty(editor.PendingAttachments);
            // 附件落库会推进 Revision 并重载当前记录：输入与已保存内容一致，不再被守卫拦截。
            Assert.Equal("N38 待添加附件", editor.Title);
            Assert.Equal("", editor.Notes);
            // 放弃：重置编辑器，待添加附件从草稿中丢弃。
            await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
            await editor.AddAttachmentsAsync([sample]);
            editor.Title = "N38 将丢弃";
            Assert.Single(editor.PendingAttachments);
            dialogs.Choice = UnsavedChoice.Discard;
            Assert.True(await page.Controller.CanLeaveAsync());
            Assert.Empty(editor.PendingAttachments);
            Assert.Equal("", editor.Title);
            Assert.False(editor.IsDirty);
        }
        finally
        {
            File.Delete(sample);
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Attachment_flush_failure_after_save_keeps_pending_items_and_blocks_leaving() => Sta.Run(async () =>
    {
        // R2-3：任务本体落库成功、附件落库失败时不得报「已保存」或静默丢文件：
        // SaveAsync 返回 false（守卫不离开），失败附件留在暂存清单，Message 给出未落库数量与原因。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var dialogs = new Dialogs { Choice = UnsavedChoice.Save };
        var attachments = new AttachmentApi { AddError = new(ErrorCodes.StorageUnavailable, "附件服务不可用") };
        var page = await Page(api, dialogs, attachments: attachments);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        var editor = (TaskEditorViewModel)Get<object>(model, "Editor");
        var sample = Path.GetTempFileName();
        try
        {
            await editor.AddAttachmentsAsync([sample]);
            editor.Title = "N38 附件保存失败";
            attachments.TaskTitle = editor.Title;
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            // 任务本体已落库，附件失败项保留在暂存清单，编辑器仍是未保存态。
            Assert.Equal(1, api.Creates);
            Assert.Single(editor.PendingAttachments);
            Assert.True(editor.IsDirty);
            Assert.Contains("附件", Get<string>(model, "Message"));
            Assert.Contains("未保存", Get<string>(model, "Message"));
            // 走离开守卫的保存分支同样返回 false，窗口不离开。
            Assert.False(await page.Controller.CanLeaveAsync());
            Assert.Single(editor.PendingAttachments);
            // 附件接口恢复后再次保存：失败项落库、暂存清空、编辑器回到干净态。
            attachments.AddError = null;
            Assert.True(await page.Controller.CanLeaveAsync());
            Assert.Empty(editor.PendingAttachments);
            Assert.False(editor.IsDirty);
            Assert.Equal(1, attachments.Adds);
        }
        finally
        {
            File.Delete(sample);
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Editing_and_staging_attachments_write_nothing_until_explicit_save() => Sta.Run(async () =>
    {
        // N38 缺陷②：显式保存才同步。编辑标题/备注、暂存或取消待添加附件都只在内存里发生，
        // 不得触发任何写接口（也就不会经 TaskChange 触发自动同步）。
        var api = new Api();
        var attachments = new AttachmentApi();
        var page = await Page(api, new(), attachments: attachments);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        var editor = (TaskEditorViewModel)Get<object>(model, "Editor");
        var sample = Path.GetTempFileName();
        try
        {
            editor.Title = "编辑中";
            editor.Notes = "备注编辑中";
            await editor.AddAttachmentsAsync([sample]);
            Assert.Single(editor.PendingAttachments);
            Assert.Equal(0, api.Creates);
            Assert.Equal(0, api.Updates);
            Assert.Equal(0, attachments.Adds);
            Assert.True(editor.RemovePendingAttachment(editor.PendingAttachments[0]));
            Assert.Equal(0, api.Creates);
            Assert.Equal(0, api.Updates);
            Assert.Equal(0, attachments.Adds);
            // 点保存才产生写操作（同步由 TaskChange 驱动）。
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.Equal(1, api.Creates);
            // 已保存任务上继续编辑文本也不算写：同步仍只由显式保存触发。
            await Get<IAsyncRelayCommand>(model, "SelectCommand").ExecuteAsync(api.Item);
            editor.Title = "已保存任务的新改动";
            Assert.Equal(0, api.Updates);
        }
        finally
        {
            File.Delete(sample);
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Pending_attachment_can_be_cancelled_before_save_and_is_not_flushed() => Sta.Run(async () =>
    {
        // N38 缺陷③：待添加附件在保存前可逐项取消，取消的项不会在保存时落库。
        var api = new Api();
        var attachments = new AttachmentApi();
        var page = await Page(api, new(), attachments: attachments);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        var editor = (TaskEditorViewModel)Get<object>(model, "Editor");
        var first = Path.GetTempFileName();
        var second = Path.GetTempFileName();
        try
        {
            await editor.AddAttachmentsAsync([first, second]);
            Assert.Equal(2, editor.PendingAttachments.Count);
            var cancelled = editor.PendingAttachments[0];
            Assert.True(editor.RemovePendingAttachment(cancelled));
            Assert.Single(editor.PendingAttachments);
            Assert.Equal(0, api.Creates);
            Assert.Equal(0, attachments.Adds);
            editor.Title = "只保留第二项";
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.Equal(1, api.Creates);
            Assert.Equal(1, attachments.Adds);
            var saved = Assert.Single(editor.Attachments);
            Assert.Equal(Path.GetFileName(second), saved.FileName);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Unsynced_task_can_enter_edit() => Sta.Run(async () =>
    {
        // N21 起编辑前不再有版本核对，从未同步过的本地任务直接进入编辑。
        var api = new Api();
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "SelectCommand").ExecuteAsync(api.Item);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Empty(Get<string>(model, "Error"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Opening_task_reads_local_copy_without_extra_pull() => Sta.Run(async () =>
    {
        // 点选任务只读本地副本；实时同步由 stream 推送驱动，选择时不再触发任何同步拉取。
        var api = new Api();
        var second = new TaskItemDto(Guid.NewGuid(), "Second", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item, second]));
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        var command = Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand");
        await command.ExecuteAsync(api.Item);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.False(Get<bool>(model, "IsBusy"));
        await command.ExecuteAsync(second);
        Assert.Equal(2, api.Gets);
        Assert.Equal(0, api.Updates);
        Assert.Equal(0, api.Creates);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.False(Get<bool>(model, "IsBusy"));
        Assert.Empty(Get<string>(model, "Error"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Unsynced_task_can_save() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Set(Get<object>(model, "Editor"), "Title", "离线新任务");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal(1, api.Creates);
        Assert.Empty(Get<string>(model, "Error"));
        Assert.Contains("已保存到此电脑", Get<string>(model, "Message"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Save_network_failure_keeps_local_copy_message() => Sta.Run(async () =>
    {
        // 后续同步 SYNC_NETWORK 不应被笼统映射成“任务操作失败，请重试。”，
        // 而应提示修改已保存在本机、联网后自动同步。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api { SaveError = new("SYNC_NETWORK", "网络请求失败。") };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Set(Get<object>(model, "Editor"), "Title", "离线新任务");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Contains("网络不可用，修改已保存在本机，联网后自动同步。", Get<string>(model, "Error"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Update_network_check_failure_reports_not_saved() => Sta.Run(async () =>
    {
        // 更新路径保存失败（SYNC_NETWORK + Tasks.Error.NetworkDeferred）时文案必须明确“未保存”，
        // 不能沿用“已保存在本机”；N21 起编辑前不再有版本核对步骤。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api { SaveError = new("SYNC_NETWORK", "网络请求失败。", MessageKey: "Tasks.Error.NetworkDeferred") };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        await Get<IAsyncRelayCommand>(model, "SelectCommand").ExecuteAsync(api.Item);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        var editor = Get<object>(model, "Editor");
        Set(editor, "Title", "断网保存");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        var error = Get<string>(model, "Error");
        Assert.Contains("网络不可用，暂无法核对最新版本；修改未保存，请恢复网络后重试。", error);
        Assert.DoesNotContain("修改已保存在本机", error);
        Assert.True(Get<bool>(model, "IsEditorOpen"));
        Assert.Equal("断网保存", Get<string>(editor, "Title"));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Latest_filter_response_wins_and_dispatcher_remains_responsive() => Sta.Run(async () =>
    {
        var first = new TaskCompletionSource<OperationResult<IReadOnlyList<TaskItemDto>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<OperationResult<IReadOnlyList<TaskItemDto>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Api { Query = q => q.Filter == TaskFilter.All ? first.Task : second.Task };
        var page = await Page(api, new()); var model = page.View.DataContext;
        var initial = page.Controller.InitializeAsync(); Assert.False(initial.IsCompleted);
        var heartbeat = false; await Dispatcher.CurrentDispatcher.InvokeAsync(() => heartbeat = true); Assert.True(heartbeat);
        Set(model, "FilterIndex", 1);
        second.SetResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item]));
        await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
        first.SetResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([])); await initial;
        Assert.Single(Items(model));
        Assert.True(page.View.Dispatcher.CheckAccess()); await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task List_loading_program_errors_are_reported_with_a_correlation_id() => Sta.Run(async () =>
    {
        var diagnostics = new Diagnostics();
        var api = new Api { Query = _ => Task.FromException<OperationResult<IReadOnlyList<TaskItemDto>>>(new InvalidOperationException("broken")) };
        var page = await Page(api, new(), diagnostics);
        await page.Controller.InitializeAsync();
        var error = Get<string>(page.View.DataContext, "ListError");
        var report = Assert.Single(diagnostics.Reports);
        Assert.Contains(report.CorrelationId, error);
        Assert.IsType<InvalidOperationException>(report.Exception);
        Assert.Empty(Items(page.View.DataContext));
        Assert.False(Get<bool>(page.View.DataContext, "IsListEmpty"));
        Assert.Equal("", Get<string>(page.View.DataContext, "Error"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Failed_filter_load_clears_stale_rows_and_keeps_list_feedback_separate() => Sta.Run(async () =>
    {
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item]));
        var page = await Page(api, new()); await page.Controller.InitializeAsync();
        Assert.Single(Items(page.View.DataContext));

        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Failure(new(ErrorCodes.StorageUnavailable, "Storage is unavailable")));
        await Get<IAsyncRelayCommand>(page.View.DataContext, "LoadCommand").ExecuteAsync(null);

        Assert.Empty(Items(page.View.DataContext));
        Assert.Equal("Storage is unavailable", Get<string>(page.View.DataContext, "ListError"));
        Assert.True(Get<bool>(page.View.DataContext, "HasListError"));
        Assert.False(Get<bool>(page.View.DataContext, "IsListEmpty"));
        Assert.Equal("", Get<string>(page.View.DataContext, "Error"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Loading_retry_replaces_stale_error_and_cannot_run_concurrently() => Sta.Run(async () =>
    {
        var retry = new TaskCompletionSource<OperationResult<IReadOnlyList<TaskItemDto>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var api = new Api
        {
            Query = _ => ++calls == 1
                ? Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Failure(new(ErrorCodes.StorageUnavailable, "Storage is unavailable")))
                : retry.Task
        };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;

        Assert.True(Get<bool>(model, "HasListError"));
        Assert.True(Get<bool>(model, "CanRetry"));
        Assert.Equal(2, Panel.GetZIndex(Assert.IsType<Border>(page.View.FindName("TaskLoadingOverlay"))));

        var load = Get<IAsyncRelayCommand>(model, "LoadCommand").ExecuteAsync(null);
        Assert.True(Get<bool>(model, "IsLoading"));
        Assert.Equal("", Get<string>(model, "ListError"));
        Assert.False(Get<bool>(model, "HasListError"));
        Assert.False(Get<bool>(model, "CanRetry"));
        Assert.False(Get<bool>(model, "CanRefresh"));
        Assert.Equal(2, Panel.GetZIndex(Assert.IsType<Border>(page.View.FindName("TaskLoadingOverlay"))));
        Assert.Equal(1, Panel.GetZIndex(Assert.IsType<Border>(page.View.FindName("TaskErrorOverlay"))));

        retry.SetResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([]));
        await load;
        Assert.False(Get<bool>(model, "IsLoading"));
        Assert.True(Get<bool>(model, "CanRefresh"));
        Assert.True(Get<bool>(model, "IsListEmpty"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Field_errors_stay_in_the_editor_and_clear_with_the_matching_input() => Sta.Run(async () =>
    {
        var api = new Api { SaveError = new(ErrorCodes.ValidationFailed, "Title is required", "Title") };
        var page = await Page(api, new());
        var model = page.View.DataContext;
        var editor = Get<object>(model, "Editor");
        Set(editor, "Title", "draft");

        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal("Title is required", Get<string>(editor, "TitleError"));
        Assert.True(Get<bool>(editor, "HasTitleError"));
        Assert.Equal("", Get<string>(model, "Error"));
        Assert.False(Get<bool>(model, "HasGeneralError"));

        Set(editor, "Title", "updated");
        Assert.Equal("", Get<string>(editor, "TitleError"));
        api.SaveError = new(ErrorCodes.StorageUnavailable, "Storage is unavailable");
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal("", Get<string>(editor, "TitleError"));
        Assert.Equal("Storage is unavailable", Get<string>(model, "Error"));
        Assert.True(Get<bool>(model, "HasGeneralError"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task New_task_clears_the_previous_delete_feedback() => Sta.Run(async () =>
    {
        var api = new Api();
        var dialogs = new Dialogs { Delete = true };
        var page = await Page(api, dialogs);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;

        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        await Get<IAsyncRelayCommand>(model, "DeleteCommand").ExecuteAsync(null);
        Assert.Equal("任务已删除", Get<string>(model, "Message"));
        Assert.Equal(1, api.Deletes);

        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Assert.Equal("", Get<string>(model, "Message"));
        Assert.Equal("", Get<string>(model, "Error"));
        Assert.Equal(0, Get<int>(model, "FilterIndex"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task New_and_toggle_restore_the_all_filter_when_the_task_would_disappear() => Sta.Run(async () =>
    {
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item]));
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;

        Set(model, "FilterIndex", 1);
        await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
        await Get<IAsyncRelayCommand>(model, "NewCommand").ExecuteAsync(null);
        Assert.Equal(0, Get<int>(model, "FilterIndex"));

        Set(model, "FilterIndex", 1);
        await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
        await Get<IAsyncRelayCommand<TaskItemDto>>(model, "SelectCommand").ExecuteAsync(api.Item);
        await Get<IAsyncRelayCommand>(model, "ToggleCommand").ExecuteAsync(null);
        Assert.Equal(0, Get<int>(model, "FilterIndex"));
        Assert.Equal("已标记完成", Get<string>(model, "Message"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Editor_is_inline_and_lets_notes_grow_without_an_action_bar() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var page = await Page(new Api(), new Dialogs());
        var editor = Assert.IsType<Mosaic.Tasks.Wpf.Views.TaskEditorView>(page.View.FindName("TaskEditorPane"));
        editor.Resources.MergedDictionaries.Add(LoadTheme());
        Arrange(editor, 520, 640);

        var form = Assert.IsType<ScrollViewer>(editor.FindName("FormScrollViewer"));
        var notes = Assert.IsType<TextBox>(editor.FindName("NotesTextBox"));
        Assert.Equal(1, Grid.GetRow(form));
        Assert.Null(editor.FindName("EditorActionBar"));
        Assert.Null(editor.FindName("SaveTask"));
        Assert.True(double.IsNaN(notes.Height));
        Assert.True(notes.MinHeight >= 120);
        Assert.True(double.IsPositiveInfinity(notes.MaxHeight));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Task_view_import_entry_lists_tasks_before_choosing_split_or_merge() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var page = await Page(new Api(), new Dialogs());
        var button = Assert.IsType<Button>(page.View.FindName("ImportTasksButton"));
        Assert.Equal("ImportTasks", AutomationProperties.GetAutomationId(button));
        Assert.Null(button.ContextMenu);
        var overlay = Assert.IsType<Border>(page.View.FindName("ImportPreviewOverlay"));
        Assert.Equal("ImportPreview", AutomationProperties.GetAutomationId(overlay));
        foreach (var id in new[] { "ImportPreviewList", "ImportModeSplit", "ImportModeMerge", "ImportConfirm", "ImportCancel" })
            Assert.NotNull(page.View.FindName(id));
        await page.Controller.DisposeAsync();
    });

    [Fact]
    public Task Editor_inline_inputs_keep_theme_foreground_and_transparent_chrome() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var page = await Page(new Api(), new Dialogs());
        var editor = Assert.IsType<Mosaic.Tasks.Wpf.Views.TaskEditorView>(page.View.FindName("TaskEditorPane"));
        editor.Resources.MergedDictionaries.Add(LoadTheme());
        editor.Visibility = Visibility.Visible;
        Arrange(editor, 520, 640);
        // 回归：带键的 InlineInput 样式必须 BasedOn 主题隐式 TextBox，否则退回系统模板，深色主题下文字变黑。
        var notes = Assert.IsType<TextBox>(editor.FindName("NotesTextBox"));
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(notes.Background).Color);
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(notes.BorderBrush).Color);
        Assert.Equal(Color.FromRgb(0x10, 0x18, 0x28), Assert.IsType<SolidColorBrush>(notes.Foreground).Color);
        var title = Assert.Single(FindVisualChildren<TextBox>(editor),
            box => System.Windows.Automation.AutomationProperties.GetAutomationId(box) == "TaskTitle");
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(title.Background).Color);
        Assert.Equal(Color.FromRgb(0x10, 0x18, 0x28), Assert.IsType<SolidColorBrush>(title.Foreground).Color);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Muted_text_meets_readability_targets_and_all_system_palettes_load() => Sta.Run(() =>
    {
        var light = LoadTheme();
        var muted = Assert.IsType<SolidColorBrush>(light[MosaicTheme.TextMutedBrushKey]).Color;
        var surface = Assert.IsType<SolidColorBrush>(light[MosaicTheme.SurfaceBrushKey]).Color;
        var selected = Assert.IsType<SolidColorBrush>(light[MosaicTheme.AccentSoftBrushKey]).Color;
        Assert.True(ContrastRatio(muted, surface) >= 4.5);
        Assert.True(ContrastRatio(muted, selected) >= 4.5);

        foreach (var name in new[] { "Light", "Dark", "HighContrast" })
        {
            var uri = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{name}.xaml", UriKind.Relative);
            var palette = Assert.IsType<ResourceDictionary>(Application.LoadComponent(uri));
            var keys = palette.Keys.Cast<object>().ToArray();
            Assert.Contains(MosaicTheme.CanvasBrushKey, keys);
            Assert.Contains(MosaicTheme.SurfaceBrushKey, keys);
            Assert.Contains(MosaicTheme.TextPrimaryBrushKey, keys);
            Assert.Contains(MosaicTheme.AccentButtonBackgroundBrushKey, keys);
        }
        var root = new ResourceDictionary();
        root.MergedDictionaries.Add(LoadTheme());
        MosaicThemeManager.Apply(root, MosaicThemeVariant.Dark);
        Assert.Equal(Color.FromRgb(0x0E, 0x11, 0x16), Assert.IsType<SolidColorBrush>(root[MosaicTheme.CanvasBrushKey]).Color);
        Assert.Equal(Color.FromRgb(0xE6, 0xED, 0xF3), Assert.IsType<SolidColorBrush>(root[MosaicTheme.TextPrimaryBrushKey]).Color);
        MosaicThemeManager.Apply(root, MosaicThemeVariant.Light);
        Assert.Equal(Color.FromRgb(0xF4, 0xF6, 0xF9), Assert.IsType<SolidColorBrush>(root[MosaicTheme.CanvasBrushKey]).Color);
        return Task.CompletedTask;
    });
    [Fact]
    public Task Navigation_uses_the_icon_contract_and_tracks_the_active_item() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var registry = new ContributionRegistry();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        Assert.Equal(2, module.Navigation.Count);
        var navigation = module.Navigation;
        Assert.Equal("任务", navigation[0].Label);
        Assert.Equal("check-square", navigation[0].IconKey);
        Assert.Equal("tasks.navigation", navigation[0].Id);
        Assert.Equal("tasks.list", navigation[0].ViewId);
        Assert.Equal(100, navigation[0].Order);
        Assert.Equal("Tasks.Navigation", navigation[0].LabelKey);
        Assert.Equal("已归档任务", navigation[1].Label);
        Assert.Equal("folder", navigation[1].IconKey);
        Assert.Equal("tasks.archived.navigation", navigation[1].Id);
        Assert.Equal("tasks.archived.list", navigation[1].ViewId);
        Assert.Equal(110, navigation[1].Order);
        Assert.Equal("Tasks.Archived.Navigation", navigation[1].LabelKey);
        Assert.NotEqual(navigation[0].ViewId, navigation[1].ViewId);

        var registration = registry.Register(module.Navigation, module.Views);
        var shell = new ShellWindow(registry, new Dialogs());
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        await shell.InitializeAsync();
        shell.ShowInTaskbar = false;
        shell.WindowStyle = WindowStyle.None;
        shell.Opacity = 0;
        shell.Show();
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Equal("任务", Get<string>(shell.DataContext, "PageTitle"));
        Assert.Equal(navigation[0].Id, Get<string?>(shell.DataContext, "CurrentNavigationId"));
        Assert.Equal(2, Assert.IsType<ItemsControl>(shell.FindName("NavigationItems")).Items.Count);
        var navigationText = FindVisualChildren<TextBlock>(shell)
            .Select(text => text.Text)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("任务", navigationText);
        var glyphs = FindVisualChildren<TextBlock>(shell)
            .Where(text => text.Name == "NavigationGlyph")
            .ToArray();
        Assert.All(glyphs, glyph => Assert.Equal("Segoe MDL2 Assets", glyph.FontFamily.Source));
        Assert.All(glyphs, glyph => Assert.Equal(13, glyph.FontSize));
        Assert.Contains(glyphs, glyph => glyph.Text == "\uE9D5");
        Assert.Contains(glyphs, glyph => glyph.Text == "\uE8B7");

        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(shell.FindName("StatusBar")).Visibility);

        await shell.DisposeAsync();
        registration.Dispose();
        shell.Close();
    });
    [Fact]
    public Task Status_bar_shows_module_status_and_opens_its_view() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var status = new StatusStub { Text = "小明", Detail = "demo@example.com", ToolTip = "小明，点击进入账户页" };
        using var registration = registry.Register(module.Navigation, module.Views, [status]);
        var shell = new ShellWindow(registry, new Dialogs());
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        await shell.InitializeAsync();
        shell.ShowInTaskbar = false;
        shell.WindowStyle = WindowStyle.None;
        shell.Opacity = 0;
        shell.Show();
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        var bar = Assert.IsType<Border>(shell.FindName("StatusBar"));
        Assert.Equal(Visibility.Visible, bar.Visibility);
        Assert.Single(Assert.IsType<ItemsControl>(shell.FindName("StatusItemsControl")).Items);
        var texts = FindVisualChildren<TextBlock>(shell).Select(text => text.Text).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("小明", texts);
        Assert.Contains("demo@example.com", texts);

        var navigate = Assert.IsAssignableFrom<IAsyncRelayCommand<string?>>(Get<object>(shell.DataContext, "NavigateToViewCommand"));
        await navigate.ExecuteAsync(status.TargetViewId);
        Assert.Equal("tasks.archived.navigation", Get<string?>(shell.DataContext, "CurrentNavigationId"));

        status.Text = "小红";
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Contains("小红", FindVisualChildren<TextBlock>(shell).Select(text => text.Text));

        await shell.DisposeAsync();
        shell.Close();
    });

    private sealed class StatusStub : IStatusContribution
    {
        private string _text = "";
        private string? _detail;
        private string? _toolTip;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public string Id => "test.status";
        public string Glyph => "\uE77B";
        public string? TargetViewId => "tasks.archived.list";
        public int Order => 0;
        public string Text { get => _text; set { _text = value; Raise(); } }
        public string? Detail { get => _detail; set { _detail = value; Raise(); } }
        public string? ToolTip { get => _toolTip; set { _toolTip = value; Raise(); } }
        private void Raise() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));
    }
    [Fact]
    public Task Shell_navigation_labels_and_page_title_follow_the_ui_language() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var registry = new ContributionRegistry();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);
        var shell = new ShellWindow(registry, new Dialogs());
        try
        {
            await shell.InitializeAsync();
            Assert.Equal("任务", Get<string>(shell.DataContext, "PageTitle"));
            var navigation = (IReadOnlyList<NavigationItem>)Get<object>(shell.DataContext, "Navigation");
            Assert.Equal(2, navigation.Count);
            Assert.Equal("任务", navigation[0].Label);
            Assert.Equal("已归档任务", navigation[1].Label);

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);

            Assert.Equal("Tasks", Get<string>(shell.DataContext, "PageTitle"));
            Assert.Equal("Tasks", navigation[0].Label);
            Assert.Equal("Archived tasks", navigation[1].Label);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await shell.DisposeAsync();
        }
    });
    [Fact]
    public Task Shell_shows_the_product_version_and_commit() => Sta.Run(async () =>
    {
        var shell = new ShellWindow(new ContributionRegistry(), new Dialogs());
        try
        {
            await shell.InitializeAsync();
            Assert.Matches(@"^Mosaic v\d+\.\d+\.\d+", shell.Title);
            var version = Assert.IsType<TextBlock>(shell.FindName("VersionText"));
            Assert.Matches(@"^v\d+\.\d+\.\d+", version.Text);
        }
        finally
        {
            await shell.DisposeAsync();
        }
    });

    [Fact]

    public Task Task_editor_and_count_text_follow_the_ui_language() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item]));
        var page = await Page(api, new());
        try
        {
            await page.Controller.InitializeAsync();
            var select = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskItemDto>>(
                page.View.DataContext.GetType().GetProperty("SelectCommand")!.GetValue(page.View.DataContext));
            await select.ExecuteAsync(api.Item);
            var editor = Get<object>(page.View.DataContext, "Editor");
            Assert.Equal("任务详情", Get<string>(editor, "Heading"));
            Assert.Equal("1 项任务", Get<string>(page.View.DataContext, "CountLabel"));

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);

            Assert.Equal("Task details", Get<string>(editor, "Heading"));
            Assert.Equal("1 task", Get<string>(page.View.DataContext, "CountLabel"));
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Archived_navigation_opens_an_independent_archived_page() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var archivedTask = new TaskItemDto(Guid.NewGuid(), "已归档", "旧笔记", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 7) { ArchivedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };
        var api = new Api();
        api.Query = query => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            query.ArchiveScope == TaskArchiveScope.Archived ? [archivedTask] : (IReadOnlyList<TaskItemDto>)[]));
        var registry = new ContributionRegistry();
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        using var registration = registry.Register(module.Navigation, module.Views);
        var shell = new ShellWindow(registry, new Dialogs());
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        try
        {
            await shell.InitializeAsync();
            var archivedNavigation = Assert.Single(registry.Navigation, item => item.Id == "tasks.archived.navigation");
            await Get<IAsyncRelayCommand>(shell.DataContext, "NavigateCommand").ExecuteAsync(archivedNavigation);
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            Assert.Equal("已归档任务", Get<string>(shell.DataContext, "PageTitle"));
            Assert.Equal("tasks.archived.navigation", Get<string?>(shell.DataContext, "CurrentNavigationId"));
            var content = Assert.IsAssignableFrom<FrameworkElement>(Get<object>(shell.DataContext, "Content"));
            var model = content.DataContext;
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Assert.Equal("已归档任务", Get<string>(model, "ListTitle"));
            Assert.Equal("1 项已归档", Get<string>(model, "CountLabel"));

            var page = Assert.IsType<TasksView>(content);
            Arrange(page, 900, 650);
            var title = FindVisualChildren<TextBlock>(page)
                .Single(text => text.Text is "已归档任务" or "任务清单");
            Assert.Equal("已归档任务", title.Text);
            var newTask = Assert.Single(FindVisualChildren<Button>(page),
                button => System.Windows.Automation.AutomationProperties.GetAutomationId(button) == "NewTask");
            Assert.Equal(Visibility.Collapsed, newTask.Visibility);
            var filter = Assert.Single(FindVisualChildren<ComboBox>(page),
                combo => System.Windows.Automation.AutomationProperties.GetAutomationId(combo) == "TaskFilter");
            Assert.Equal(Visibility.Collapsed, filter.Visibility);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await shell.DisposeAsync();
            shell.Close();
        }
    });
    [Fact]
    public Task Archived_page_restores_a_task_and_keeps_the_page_on_the_archived_list() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var archivedTask = new TaskItemDto(Guid.NewGuid(), "已归档", "", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 7) { ArchivedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };
        var api = new Api { Item = archivedTask };
        var restored = 0;
        var restoredRequests = new List<SetTaskArchivedRequest>();
        api.Query = query => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            query.ArchiveScope == TaskArchiveScope.Archived && restored == 0 ? [archivedTask] : (IReadOnlyList<TaskItemDto>)[]));
        api.Archive = request =>
        {
            restoredRequests.Add(request);
            if (!request.IsArchived) restored++;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(archivedTask with
            {
                ArchivedAtUtc = request.IsArchived ? archivedTask.ArchivedAtUtc ?? DateTimeOffset.UtcNow : null,
                RestoredAtUtc = request.IsArchived ? archivedTask.RestoredAtUtc : DateTimeOffset.UtcNow,
                Revision = archivedTask.Revision + 1
            }));
        };
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var contribution = Assert.Single(module.Views, view => view.Id == "tasks.archived.list");
        var page = contribution.Factory.Create();
        try
        {
            await page.Controller.InitializeAsync();
            var model = page.View.DataContext;
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Assert.Equal("已归档任务", Get<string>(model, "ListTitle"));
            Assert.Equal("1 项已归档", Get<string>(model, "CountLabel"));

            var select = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskItemDto>>(model.GetType().GetProperty("SelectCommand")!.GetValue(model));
            await select.ExecuteAsync(archivedTask);
            Assert.True(Get<bool>(model, "IsEditorOpen"));

            var archive = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("ArchiveCommand")!.GetValue(model));
            await archive.ExecuteAsync(null);
            var request = Assert.Single(restoredRequests);
            Assert.Equal(archivedTask.Id, request.Id);
            Assert.False(request.IsArchived);
            Assert.Equal(archivedTask.Revision, request.ExpectedRevision);
            Assert.Equal("任务已恢复到活跃列表。", Get<string>(model, "Message"));
            Assert.True(Get<bool>(model, "HasMessage"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal("没有归档任务", Get<string>(model, "EmptyTitle"));
            Assert.True(Get<bool>(model, "IsListEmpty"));
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Restoring_an_archived_task_shows_the_toast_without_shifting_the_task_list() => Sta.Run(async () =>
    {
        // 回归：归档/恢复的结果提示原本是占据 Grid 行的内联提示条，
        // 出现或消失时把任务列表整体上下推移，导致鼠标原地点击落到相邻任务（错位点中第 3 个）。
        // 现在提示是悬浮在列表右下角的浮层，出现时不应改变列表的几何位置。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var archivedTask = new TaskItemDto(Guid.NewGuid(), "已归档", "", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 7) { ArchivedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };
        var api = new Api { Item = archivedTask };
        var restored = 0;
        api.Query = query => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            query.ArchiveScope == TaskArchiveScope.Archived && restored == 0 ? [archivedTask] : (IReadOnlyList<TaskItemDto>)[]));
        api.Archive = request =>
        {
            if (!request.IsArchived) restored++;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(archivedTask with { Revision = archivedTask.Revision + 1 }));
        };
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var contribution = Assert.Single(module.Views, view => view.Id == "tasks.archived.list");
        var page = contribution.Factory.Create();
        try
        {
            await page.Controller.InitializeAsync();
            var view = page.View;
            view.Resources.MergedDictionaries.Add(LoadTheme());
            var model = view.DataContext!;

            var toast = Assert.IsType<Border>(view.FindName("ListMessageToast"));
            Assert.Equal(Visibility.Collapsed, toast.Visibility);
            Assert.False(toast.IsHitTestVisible);

            Arrange(view, 920, 780);
            var list = Assert.IsType<Grid>(view.FindName("TaskListPane"));
            var listHeightBefore = list.ActualHeight;

            var select = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskItemDto>>(model.GetType().GetProperty("SelectCommand")!.GetValue(model));
            await select.ExecuteAsync(archivedTask);
            var archive = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("ArchiveCommand")!.GetValue(model));
            await archive.ExecuteAsync(null);
            view.UpdateLayout();

            Assert.True(Get<bool>(model, "ShowListMessage"));
            Assert.Equal(Visibility.Visible, toast.Visibility);
            // 关键断言：提示出现后列表高度不变，即浮层没有推挤列表。
            Assert.Equal(listHeightBefore, list.ActualHeight);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    [Fact]
    public Task Archived_page_keeps_its_archived_filter_and_active_page_follows_the_default_filter() => Sta.Run(async () =>
    {
        var api = new Api();
        var settings = new SettingsCore();
        settings.Values["tasks.defaultFilter"] = "Open";
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), settings));
        await module.ActivateAsync();
        var archivedContribution = Assert.Single(module.Views, view => view.Id == "tasks.archived.list");
        var archivedPage = archivedContribution.Factory.Create();
        var activeContribution = Assert.Single(module.Views, view => view.Id == "tasks.list");
        var activePage = activeContribution.Factory.Create();
        try
        {
            await archivedPage.Controller.InitializeAsync();
            await activePage.Controller.InitializeAsync();
            Assert.Equal(3, Get<int>(archivedPage.View.DataContext, "FilterIndex"));
            Assert.Equal(1, Get<int>(activePage.View.DataContext, "FilterIndex"));
        }
        finally
        {
            await activePage.Controller.DisposeAsync();
            await archivedPage.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Archived_page_locks_its_filter_when_settings_arrive_late() => Sta.Run(async () =>
    {
        var api = new Api();
        var target = new TaskUiSettingsTarget();
        var model = new TasksViewModel(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(),
            null, target, null, archivedOnly: true);
        try
        {
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Assert.False(Get<bool>(model, "ShowNewTask"));
            Assert.False(Get<bool>(model, "ShowFilterChooser"));
            Assert.False(Get<IAsyncRelayCommand>(model, "NewCommand").CanExecute(null));

            Set(model, "FilterIndex", 1);
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Set(model, "FilterIndex", 0);
            Assert.Equal(3, Get<int>(model, "FilterIndex"));

            target.Apply(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tasks.defaultFilter"] = "Open",
                ["tasks.confirmDelete"] = true
            });
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Assert.Equal("已归档任务", Get<string>(model, "ListTitle"));
            Assert.False(Get<bool>(model, "ShowNewTask"));
            Assert.False(Get<bool>(model, "ShowFilterChooser"));

            await model.InitializeAsync();
            Assert.Equal(3, Get<int>(model, "FilterIndex"));
            Assert.False(Get<IAsyncRelayCommand>(model, "NewCommand").CanExecute(null));
        }
        finally
        {
            await model.DisposeAsync();
        }
    });
    [Fact]
    public Task Settings_row_text_follows_the_ui_language() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new SettingsApi
        {
            Definitions = new ShellSettingSource().Definitions.ToArray()
        };
        var module = new SettingsUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var page = Assert.Single(module.Views).Factory.Create();
        try
        {
            await page.Controller.InitializeAsync();
            SetProperty(page.View.DataContext, "ShowAdvanced", true);
            SetProperty(page.View.DataContext, "SelectedSection", Enum.Parse(Get<object>(page.View.DataContext, "SelectedSection").GetType(), "Appearance"));
            static string RowText(object model, string id, string property)
            {
                var row = VisibleRows(model).Cast<object>()
                    .Single(item => (string)item.GetType().GetProperty("Id")!.GetValue(item)! == id);
                return (string)row.GetType().GetProperty(property)!.GetValue(row)!;
            }

            Assert.Equal("主题", RowText(page.View.DataContext, "appearance.theme", "DisplayName"));
            Assert.Equal("界面语言", RowText(page.View.DataContext, "ui.language", "DisplayName"));

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);

            Assert.Equal("Theme", RowText(page.View.DataContext, "appearance.theme", "DisplayName"));
            Assert.Equal("Interface language", RowText(page.View.DataContext, "ui.language", "DisplayName"));
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Empty_state_copy_and_count_follow_the_active_filter() => Sta.Run(async () =>
    {
        var page = await Page(new Api(), new()); await page.Controller.InitializeAsync();
        var model = page.View.DataContext; var filter = model.GetType().GetProperty("FilterIndex")!;

        filter.SetValue(model, 1); await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
        Assert.Equal("没有未完成任务", Get<string>(model, "EmptyTitle"));
        Assert.Equal("0 项未完成", Get<string>(model, "CountLabel"));

        filter.SetValue(model, 2); await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
        Assert.Equal("还没有已完成的任务", Get<string>(model, "EmptyTitle"));
        Assert.Equal("0 项已完成", Get<string>(model, "CountLabel"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Refreshing_the_list_updates_rows_in_place_and_skips_notes() => Sta.Run(async () =>
    {
        // 列表刷新按 Id 复用行对象：选择、容器与滚动都不重建，只把变化的字段通知出去；
        // 列表查询本身不再携带备注。
        var api = new Api();
        var now = DateTimeOffset.UtcNow;
        var newer = api.Item with { Id = Guid.NewGuid(), Title = "较新", CreatedAtUtc = now, UpdatedAtUtc = now };
        var older = api.Item with { Id = Guid.NewGuid(), Title = "较旧", CreatedAtUtc = now.AddMinutes(-10), UpdatedAtUtc = now };
        TaskQuery? listed = null;
        api.Query = query =>
        {
            listed = query;
            return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([newer, older]));
        };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        var rows = Items(model).Cast<Mosaic.Tasks.Wpf.Internal.TaskListItemViewModel>().ToArray();
        Assert.Equal(2, rows.Length);

        var updated = newer with { Title = "较新（已改）", IsCompleted = true, Revision = newer.Revision + 1 };
        api.Query = query =>
        {
            listed = query;
            return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([updated, older]));
        };
        await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecuteAsync(null);

        var after = Items(model).Cast<Mosaic.Tasks.Wpf.Internal.TaskListItemViewModel>().ToArray();
        Assert.Same(rows[0], after[0]);
        Assert.Same(rows[1], after[1]);
        Assert.Equal("较新（已改）", after[0].Title);
        Assert.True(after[0].IsCompleted);
        Assert.Equal("较旧", after[1].Title);
        Assert.False(after[1].IsCompleted);
        Assert.False(listed!.IncludeNotes);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Selecting_a_list_row_loads_the_editor_and_keeps_the_row_selected() => Sta.Run(async () =>
    {
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([api.Item]));
        var page = await Page(api, new()); await page.Controller.InitializeAsync();
        page.View.Resources.MergedDictionaries.Add(LoadTheme());
        var model = page.View.DataContext; var row = Assert.Single(Items(model));
        Arrange(page.View, 900, 650);
        var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));
        Assert.Single(list.Items);

        list.SelectedIndex = 0;
        page.View.UpdateLayout();

        Assert.Same(row, Get<object>(model, "SelectedItem"));
        var current = Assert.IsType<TaskItemDto>(Get<object>(Get<object>(model, "Editor"), "Current"));
        Assert.Equal(api.Item.Id, current.Id);
        list.UpdateLayout();
        var container = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
        container.ApplyTemplate();
        var rowBorder = Assert.IsType<Border>(container.Template.FindName("TaskRow", container));
        var selection = Assert.IsType<Border>(container.Template.FindName("TaskSelectionIndicator", container));
        Assert.Equal(Visibility.Visible, selection.Visibility);
        Assert.Equal(3, selection.Width);
        Assert.False(selection.IsHitTestVisible);
        Assert.Same(page.View.FindResource(MosaicTheme.SelectedSurfaceBrushKey), rowBorder.Background);
        Assert.Same(page.View.FindResource(MosaicTheme.SelectionIndicatorBrushKey), selection.Background);
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Empty_state_offers_a_working_new_task_action() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var api = new Api();
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        try
        {
            Arrange(page.View, 900, 650);
            var overlay = Assert.IsType<Border>(page.View.FindName("TaskEmptyOverlay"));
            Assert.Equal(Visibility.Visible, overlay.Visibility);
            Assert.True(overlay.IsHitTestVisible);
            var button = Assert.IsType<Button>(page.View.FindName("EmptyNewTaskButton"));
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.True(button.IsEnabled);
            var model = page.View.DataContext!;
            Assert.Same(Get<object>(model, "NewCommand"), button.Command);
            Assert.True(Get<IAsyncRelayCommand>(model, "NewCommand").CanExecute(null));
            Assert.False(Get<bool>(model, "ShowNewTask") is false);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Planned_date_chip_marks_today_overdue_and_hides_when_undated() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var now = DateTimeOffset.UtcNow;
        var todayTask = new TaskItemDto(Guid.NewGuid(), "今天任务", "", false, now, now, 1) { PlannedDateUtc = today };
        var overdueTask = new TaskItemDto(Guid.NewGuid(), "逾期任务", "", false, now, now, 1) { PlannedDateUtc = today.AddDays(-3) };
        var futureTask = new TaskItemDto(Guid.NewGuid(), "以后任务", "", false, now, now, 1) { PlannedDateUtc = today.AddDays(10) };
        var undatedTask = new TaskItemDto(Guid.NewGuid(), "无日期任务", "", false, now, now, 1);
        var api = new Api
        {
            Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([todayTask, overdueTask, futureTask, undatedTask]))
        };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        try
        {
            var theme = LoadTheme();
            var dark = new ResourceDictionary
            {
                Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Palettes/Dark.xaml", UriKind.Relative)
            };
            theme.MergedDictionaries.Add(dark);
            page.View.Resources.MergedDictionaries.Add(theme);
            Arrange(page.View, 900, 800);
            var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));
            var expectedBackgrounds = new Dictionary<Guid, object?>
            {
                [todayTask.Id] = dark[MosaicTheme.AccentSoftBrushKey],
                [overdueTask.Id] = dark[MosaicTheme.DangerSoftBrushKey],
                [futureTask.Id] = Brushes.Transparent
            };
            foreach (var task in new[] { todayTask, overdueTask, futureTask, undatedTask })
            {
                var title = Assert.Single(FindVisualChildren<TextBlock>(list), text => text.Text == task.Title);
                var row = Assert.IsType<ListBoxItem>(ItemsControl.ContainerFromElement(list, title));
                var chip = Assert.Single(FindVisualChildren<Border>(row), border => border.Name == "PlannedDateChip");
                if (task.PlannedDateUtc is null)
                {
                    Assert.Equal(Visibility.Collapsed, chip.Visibility);
                    continue;
                }
                Assert.Equal(Visibility.Visible, chip.Visibility);
                var label = Assert.Single(FindVisualChildren<TextBlock>(chip));
                Assert.NotEqual("", label.Text);
                Assert.Equal(expectedBackgrounds[task.Id], chip.Background);
                if (task.Id == todayTask.Id) Assert.Equal("今天", label.Text);
                if (task.Id == overdueTask.Id)
                {
                    Assert.Contains("3", label.Text);
                    Assert.Contains("逾期", label.Text);
                }
            }
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Theory]
    [InlineData(MosaicThemeVariant.Light)]
    [InlineData(MosaicThemeVariant.Dark)]
    public Task Fluent_interaction_brushes_preserve_text_contrast(MosaicThemeVariant variant) => Sta.Run(() =>
    {
        UiTestApplication.EnsureTheme();
        var host = new Grid { Resources = LoadTheme() };
        MosaicThemeManager.Apply(host.Resources, variant);
        Color ColorOf(ComponentResourceKey key) => Assert.IsType<SolidColorBrush>(host.FindResource(key)).Color;

        foreach (var (foreground, background) in new[]
        {
            (MosaicTheme.TextPrimaryBrushKey, MosaicTheme.ControlHoverBrushKey),
            (MosaicTheme.TextPrimaryBrushKey, MosaicTheme.ControlPressedBrushKey),
            (MosaicTheme.TextSecondaryBrushKey, MosaicTheme.SelectedSurfaceBrushKey),
            (MosaicTheme.AccentButtonTextBrushKey, MosaicTheme.AccentButtonBackgroundBrushKey),
            (MosaicTheme.AccentButtonTextBrushKey, MosaicTheme.AccentHoverBrushKey),
            (MosaicTheme.AccentButtonTextBrushKey, MosaicTheme.AccentPressedBrushKey),
            (MosaicTheme.NavigationSelectionTextBrushKey, MosaicTheme.NavigationSelectionBrushKey),
            (MosaicTheme.DangerBrushKey, MosaicTheme.DangerSoftBrushKey)
        })
        {
            var ratio = ContrastRatio(ColorOf(foreground), ColorOf(background));
            Assert.True(ratio >= 4.5, $"{variant}: {foreground.ResourceId} on {background.ResourceId} has contrast {ratio:F2}.");
        }

        Assert.True(ContrastRatio(ColorOf(MosaicTheme.SelectionIndicatorBrushKey), ColorOf(MosaicTheme.SelectedSurfaceBrushKey)) >= 3);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Task_list_titles_use_readable_theme_colors_in_dark_mode() => Sta.Run(async () =>
    {
        var api = new Api();
        var active = api.Item with { Title = "Active task" };
        var completed = api.Item with { Id = Guid.NewGuid(), Title = "Completed task", IsCompleted = true };
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([active, completed]));
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        try
        {
            var theme = LoadTheme();
            var dark = new ResourceDictionary
            {
                Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Palettes/Dark.xaml", UriKind.Relative)
            };
            theme.MergedDictionaries.Add(dark);
            page.View.Resources.MergedDictionaries.Add(theme);
            Arrange(page.View, 900, 650);
            var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));
            var primary = Assert.IsType<SolidColorBrush>(dark[MosaicTheme.TextPrimaryBrushKey]).Color;
            var secondary = Assert.IsType<SolidColorBrush>(dark[MosaicTheme.TextSecondaryBrushKey]).Color;

            foreach (var task in new[] { active, completed })
            {
                var title = Assert.Single(FindVisualChildren<TextBlock>(list), text => text.Text == task.Title);
                var container = Assert.IsType<ListBoxItem>(ItemsControl.ContainerFromElement(list, title));
                var row = Assert.IsType<Border>(container.Template.FindName("TaskRow", container));
                var foreground = Assert.IsType<SolidColorBrush>(title.Foreground).Color;
                Assert.Equal(task.IsCompleted ? secondary : primary, foreground);
                if (task.IsCompleted)
                    Assert.Equal(TextDecorationLocation.Strikethrough, Assert.Single(title.TextDecorations).Location);

                var background = Assert.IsType<SolidColorBrush>(row.Background).Color;
                Assert.True(ContrastRatio(foreground, background) >= 4.5);
                container.IsSelected = true;
                page.View.UpdateLayout();
                var selectedBackground = Assert.IsType<SolidColorBrush>(row.Background).Color;
                Assert.Equal(Assert.IsType<SolidColorBrush>(dark[MosaicTheme.SelectedSurfaceBrushKey]).Color, selectedBackground);
                Assert.Equal(foreground, Assert.IsType<SolidColorBrush>(title.Foreground).Color);
                Assert.True(ContrastRatio(foreground, selectedBackground) >= 4.5);
                container.IsSelected = false;
            }
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Theory]
    [InlineData(MosaicThemeVariant.Light)]
    [InlineData(MosaicThemeVariant.Dark)]
    [InlineData(MosaicThemeVariant.HighContrast)]
    public Task Task_list_renders_status_marks_and_shows_paperclip_only_with_attachments(MosaicThemeVariant variant) => Sta.Run(async () =>
    {
        var api = new Api();
        var open = api.Item with { Title = "Open task", AttachmentCount = 2 };
        var done = api.Item with { Id = Guid.NewGuid(), Title = "Done task", IsCompleted = true };
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([open, done]));
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        try
        {
            var resources = LoadTheme();
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/Mosaic.Presentation.Wpf;component/Themes/Palettes/{variant}.xaml", UriKind.Relative)
            });
            page.View.Resources.MergedDictionaries.Add(resources);
            Arrange(page.View, 900, 650);
            var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));
            foreach (var task in new[] { open, done })
            {
                var title = Assert.Single(FindVisualChildren<TextBlock>(list), text => text.Text == task.Title);
                var row = Assert.IsType<ListBoxItem>(ItemsControl.ContainerFromElement(list, title));
                var state = Assert.Single(FindVisualChildren<Button>(row), button => button.Name == "CompletionBadge");
                // 主列表每行始终显示完成框：34×34 命中区内的 20×20 方框；未完成为主题表面色空方框，已完成为强调色实心方块 + 对勾。
                Assert.Equal(Visibility.Visible, state.Visibility);
                // 34 DIP 命中区在 125% 等系统缩放下经像素取整会落在 33.6 DIP，按半个逻辑像素容差断言。
                Assert.InRange(state.ActualWidth, 33.5, 34.5);
                Assert.InRange(state.ActualHeight, 33.5, 34.5);
                var box = Assert.Single(FindVisualChildren<Border>(state), border => border.Name == "Box");
                var mark = Assert.Single(FindVisualChildren<System.Windows.Shapes.Path>(state), path => path.Name == "CompletionMark");
                Assert.Equal(20d, box.ActualWidth, 1);
                Assert.Equal(20d, box.ActualHeight, 1);
                Assert.Equal(new CornerRadius(10), box.CornerRadius);
                Assert.Equal(12d, mark.Width, 1);
                // 完成框与标题之间至少留 6 逻辑像素。
                var stateX = state.TranslatePoint(new Point(0, 0), row).X;
                var titleX = title.TranslatePoint(new Point(0, 0), row).X;
                Assert.True(titleX - (stateX + state.ActualWidth) >= 6, $"完成框与标题间距不足：{titleX - (stateX + state.ActualWidth)}");
                if (task.IsCompleted)
                {
                    Assert.Same(resources[MosaicTheme.AccentButtonBackgroundBrushKey], box.Background);
                    Assert.Equal(0d, box.BorderThickness.Left);
                    Assert.Equal(Visibility.Visible, mark.Visibility);
                    Assert.Same(resources[MosaicTheme.AccentButtonTextBrushKey], mark.Stroke);
                    Assert.True(mark.ActualWidth > 0 && mark.ActualHeight > 0);
                }
                else
                {
                    Assert.Same(resources[MosaicTheme.SurfaceBrushKey], box.Background);
                    Assert.Same(resources[MosaicTheme.BorderBrushKey], box.BorderBrush);
                    Assert.Equal(1.5d, box.BorderThickness.Left, 1);
                    Assert.Equal(Visibility.Collapsed, mark.Visibility);
                }
                // 完成框仍保留行级无障碍名称，完成状态文案仍在其中。
                var viewModel = Assert.IsType<TaskListItemViewModel>(row.DataContext);
                Assert.Contains(viewModel.CompletionLabel, System.Windows.Automation.AutomationProperties.GetName(row));
                var badge = Assert.Single(FindVisualChildren<Border>(row), border => border.Name == "AttachmentBadge");
                Assert.Equal(task.HasAttachments ? Visibility.Visible : Visibility.Collapsed, badge.Visibility);
                if (task.HasAttachments)
                {
                    var clip = Assert.IsType<System.Windows.Shapes.Path>(badge.Child);
                    Assert.Same(resources[MosaicTheme.AccentTextBrushKey], clip.Stroke);
                    Assert.False(clip.RenderedGeometry.IsEmpty());
                    Assert.Equal(TaskLocalization.AttachmentCountLabel(task.AttachmentCount), badge.ToolTip);
                }
            }
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Task_list_completion_box_toggles_completion_without_opening_details_or_multiselect() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var completed = false;
        long revision = 3;
        var requests = new List<SetTaskCompletedRequest>();
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            [new TaskItemDto(id, "任务", "", completed, now, now, revision)]));
        api.Complete = request =>
        {
            requests.Add(request);
            completed = request.IsCompleted;
            revision = request.ExpectedRevision + 1;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(
                new TaskItemDto(id, "任务", "", completed, now, now, revision)));
        };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var listsAfterLoad = api.Lists;
        var model = page.View.DataContext;
        Arrange(page.View, 900, 650);
        var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));

        async Task ToggleAsync()
        {
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var badge = Assert.Single(FindVisualChildren<Button>(row), button => button.Name == "CompletionBadge");
            Assert.Equal(Visibility.Visible, badge.Visibility);
            Assert.Same(row.DataContext, badge.CommandParameter);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Null(Get<object?>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "HasMultiSelection"));
            // 完成框上的预览隧道事件不参与行选中/多选。
            badge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
            Assert.Null(Get<object?>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "HasMultiSelection"));
            var command = Assert.IsAssignableFrom<IAsyncRelayCommand<TaskListItemViewModel>>(badge.Command);
            await command.ExecuteAsync((TaskListItemViewModel)badge.CommandParameter);
            // 切换完成不打开详情/编辑器，也不进入多选。
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Null(Get<object?>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "HasMultiSelection"));
        }

        await ToggleAsync();
        var first = Assert.Single(requests);
        Assert.Equal(id, first.Id);
        Assert.True(first.IsCompleted);
        Assert.Equal(3L, first.ExpectedRevision);
        Assert.True(Assert.Single(Items(model).Cast<TaskListItemViewModel>()).IsCompleted);
        // 乐观切换：成功后不再整表刷新，也不进入加载态。
        Assert.False(Get<bool>(model, "IsLoading"));
        Assert.Equal(listsAfterLoad, api.Lists);

        // 未完成→完成→未完成：行 Revision 随回包递增并作为下一次的 ExpectedRevision。
        await ToggleAsync();
        Assert.Equal(2, requests.Count);
        Assert.False(requests[1].IsCompleted);
        Assert.Equal(4L, requests[1].ExpectedRevision);
        Assert.False(Assert.Single(Items(model).Cast<TaskListItemViewModel>()).IsCompleted);
        Assert.False(Get<bool>(model, "IsLoading"));
        Assert.Equal(listsAfterLoad, api.Lists);
        api.Complete = request =>
        {
            requests.Add(request);
            return Task.FromResult(OperationResult<TaskItemDto>.Failure(new(ErrorCodes.Conflict, "stale revision")));
        };
        await ToggleAsync();
        Assert.Equal(3, requests.Count);
        Assert.True(requests[2].IsCompleted);
        Assert.False(Assert.Single(Items(model).Cast<TaskListItemViewModel>()).IsCompleted);
        Assert.False(string.IsNullOrEmpty(Get<string>(model, "Error")));
        Assert.True(Get<bool>(model, "HasConflict"));
        // 冲突后做一次静默对账（ListAsync），但不显示加载遮罩。
        Assert.Equal(listsAfterLoad + 1, api.Lists);
        Assert.False(Get<bool>(model, "IsLoading"));
        await page.Controller.DisposeAsync();
    });
    [Fact]
    public Task Task_list_completion_is_optimistic_and_conflicts_reconcile_silently() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var completed = false;
        long revision = 3;
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            [new TaskItemDto(id, "任务", "", completed, now, now, revision)]));
        var gate = new TaskCompletionSource<OperationResult<TaskItemDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<SetTaskCompletedRequest>();
        api.Complete = request => { requests.Add(request); return gate.Task; };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var listsAfterLoad = api.Lists;
        var model = page.View.DataContext;
        try
        {
            var item = Assert.Single(Items(model).Cast<TaskListItemViewModel>());
            var command = Get<IAsyncRelayCommand<TaskListItemViewModel>>(model, "ToggleCompletedCommand");

            // API 未返回时行已翻转；不进入忙碌态，列表仍可交互。
            var first = command.ExecuteAsync(item);
            Assert.True(item.IsCompleted);
            Assert.False(Get<bool>(model, "IsLoading"));
            Assert.False(Get<bool>(model, "IsBusy"));
            Assert.False(command.CanExecute(item));
            // 进行中重复点击不会发出第二次请求。
            await command.ExecuteAsync(item);
            Assert.Single(requests);

            completed = true; revision = 4;
            gate.SetResult(OperationResult<TaskItemDto>.Success(new TaskItemDto(id, "任务", "", completed, now, now, revision)));
            await first;
            Assert.True(item.IsCompleted);
            Assert.Equal(4L, item.Revision);
            // 成功不再整表刷新。
            Assert.Equal(listsAfterLoad, api.Lists);

            // 冲突：先乐观翻转，失败后回滚，并静默对账一次。
            var conflict = new TaskCompletionSource<OperationResult<TaskItemDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Complete = request => { requests.Add(request); return conflict.Task; };
            var second = command.ExecuteAsync(item);
            Assert.False(item.IsCompleted);
            Assert.False(Get<bool>(model, "IsLoading"));
            conflict.SetResult(OperationResult<TaskItemDto>.Failure(new(ErrorCodes.Conflict, "stale revision")));
            await second;
            Assert.True(item.IsCompleted);
            Assert.Equal(4L, item.Revision);
            Assert.Equal(listsAfterLoad + 1, api.Lists);
            Assert.False(Get<bool>(model, "IsLoading"));
            Assert.True(Get<bool>(model, "HasConflict"));
            Assert.Equal(2, requests.Count);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Task_list_completion_switches_hidden_filter_to_all_and_reloads_silently() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var completed = false;
        long revision = 3;
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            [new TaskItemDto(id, "任务", "", completed, now, now, revision)]));
        api.Complete = request =>
        {
            completed = request.IsCompleted;
            revision++;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(
                new TaskItemDto(id, "任务", "", completed, now, now, revision)));
        };
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        try
        {
            Set(model, "FilterIndex", 1);
            await Get<IAsyncRelayCommand>(model, "LoadCommand").ExecutionTask!;
            Assert.Equal(1, Get<int>(model, "FilterIndex"));
            var listsBefore = api.Lists;
            var item = Assert.Single(Items(model).Cast<TaskListItemViewModel>());

            // 未完成筛选下勾选完成：自动切到「全部」并以静默方式补取完整列表。
            await Get<IAsyncRelayCommand<TaskListItemViewModel>>(model, "ToggleCompletedCommand").ExecuteAsync(item);
            Assert.Equal(0, Get<int>(model, "FilterIndex"));
            Assert.Equal(listsBefore + 1, api.Lists);
            Assert.False(Get<bool>(model, "IsLoading"));
            Assert.Same(item, Assert.Single(Items(model).Cast<TaskListItemViewModel>()));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Silent_background_refresh_failure_keeps_rows_without_list_error() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var item = new TaskItemDto(Guid.NewGuid(), "保留行", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3);
        var fail = false;
        var api = new Api();
        api.Query = _ => Task.FromResult(fail
            ? OperationResult<IReadOnlyList<TaskItemDto>>.Failure(new(ErrorCodes.StorageUnavailable, "offline"))
            : OperationResult<IReadOnlyList<TaskItemDto>>.Success([item]));
        var changes = new Changes();
        var page = await Page(api, new(), changes: changes);
        await page.Controller.InitializeAsync();
        var model = page.View.DataContext;
        try
        {
            Assert.Single(Items(model));
            fail = true;
            Assert.NotNull(changes.Observer);
            changes.Observer!(new TaskChange(item.Id, 4, TaskChangeKind.Updated));
            await Task.Delay(300);
            // 后台静默刷新失败：保留现有行，不切换到列表错误页。
            Assert.Single(Items(model));
            Assert.Equal("", Get<string>(model, "ListError"));
            Assert.False(Get<bool>(model, "HasListError"));
            Assert.False(Get<bool>(model, "IsLoading"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Archived_page_does_not_offer_completion_toggle() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var archivedTask = new TaskItemDto(Guid.NewGuid(), "已归档", "", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 7)
        { ArchivedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };
        var api = new Api { Item = archivedTask };
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success([archivedTask]));
        var module = new TasksUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var contribution = Assert.Single(module.Views, view => view.Id == "tasks.archived.list");
        var page = contribution.Factory.Create();
        try
        {
            await page.Controller.InitializeAsync();
            var model = page.View.DataContext;
            Assert.False(Get<bool>(model, "ShowCompletionToggle"));
            Arrange(page.View, 900, 650);
            var list = Assert.IsType<ListBox>(page.View.FindName("TaskListBox"));
            var row = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(0));
            var badge = Assert.Single(FindVisualChildren<Button>(row), button => button.Name == "CompletionBadge");
            // 归档页只读展示完成状态：标识可见但不可点击。
            Assert.Equal(Visibility.Visible, badge.Visibility);
            Assert.False(badge.IsEnabled);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });
    [Fact]
    public Task Accent_button_text_and_disabled_colors_are_not_overridden_by_a_textblock_style() => Sta.Run(() =>
    {
        var resources = LoadTheme();
        Assert.DoesNotContain(typeof(TextBlock), resources.Keys.Cast<object>());

        var label = new TextBlock { Text = "保存任务" };
        var button = new Button { Content = label, Style = Assert.IsType<Style>(resources[MosaicTheme.AccentButtonKey]) };
        var host = new Grid { Resources = resources };
        host.Children.Add(button);
        var size = new Size(240, 80);
        host.Measure(size); host.Arrange(new Rect(size)); host.UpdateLayout();

        Assert.Equal(Color.FromRgb(255, 255, 255), Assert.IsType<SolidColorBrush>(label.Foreground).Color);
        button.IsEnabled = false; host.UpdateLayout();
        Assert.Equal(Color.FromRgb(0x6B, 0x7A, 0x8C), Assert.IsType<SolidColorBrush>(label.Foreground).Color);
        return Task.CompletedTask;
    });
    [Fact]
    public Task Shared_theme_provides_custom_combo_box_popup_and_item_templates() => Sta.Run(() =>
    {
        var resources = LoadTheme();
        var comboBox = new ComboBox
        {
            Style = Assert.IsType<Style>(resources[typeof(ComboBox)]),
            ItemsSource = new[] { "全部任务", "未完成", "已完成" },
            SelectedIndex = 0
        };
        var option = new ComboBoxItem
        {
            Content = "未完成",
            Style = Assert.IsType<Style>(resources[typeof(ComboBoxItem)])
        };
        var host = new Grid { Resources = resources };
        host.Children.Add(comboBox);
        host.Children.Add(option);

        Arrange(host, 320, 120);
        comboBox.ApplyTemplate();
        option.ApplyTemplate();

        var popup = Assert.IsType<Popup>(comboBox.Template.FindName("PART_Popup", comboBox));
        Assert.Equal(PlacementMode.Bottom, popup.Placement);
        var popupSurface = Assert.IsType<Border>(popup.Child);
        Assert.Equal(new CornerRadius(9), popupSurface.CornerRadius);
        Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), Assert.IsType<SolidColorBrush>(popupSurface.Background).Color);

        var optionSurface = Assert.IsType<Border>(option.Template.FindName("ItemBorder", option));
        Assert.Equal(new CornerRadius(7), optionSurface.CornerRadius);
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(optionSurface.Background).Color);
        return Task.CompletedTask;
    });
    [Fact]
    public void Tasks_wpf_owns_its_ui_and_does_not_depend_on_shell_private_resources()
    {
        var root = FindRepositoryRoot();
        var projectRoot = Path.Combine(root, "src", "Modules", "Tasks", "Mosaic.Tasks.Wpf");
        var files = Directory.GetFiles(projectRoot, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                && Path.GetExtension(path) is ".cs" or ".xaml" or ".csproj");

        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("Mosaic.Shell.Wpf", source);
            Assert.DoesNotContain("{DynamicResource AccentButton}", source);
            Assert.DoesNotContain("{DynamicResource TextSecondaryBrush}", source);
            Assert.DoesNotContain("{DynamicResource DangerBrush}", source);
            Assert.DoesNotContain("{DynamicResource FocusBrush}", source);
        }
    }
    [Fact]
    public Task Empty_contributions_create_empty_shell_and_duplicate_contributions_are_atomic() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        var shell = new ShellWindow(registry, new Dialogs()); await shell.InitializeAsync();
        Assert.Null(Get<FrameworkElement?>(shell.DataContext, "Content"));
        Assert.Empty(Get<IReadOnlyList<NavigationItem>>(shell.DataContext, "Navigation"));
        Assert.Equal(Visibility.Visible, ((UIElement)shell.FindName("EmptyWorkspace")!).Visibility);
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var registration = registry.Register(module.Navigation, module.Views);
        Assert.Throws<InvalidOperationException>(() => { registry.Register(module.Navigation, module.Views); });
        Assert.Equal(2, registry.Navigation.Count);
        Assert.Throws<InvalidOperationException>(() => { new ContributionRegistry().Register(module.Navigation, []); });
        await Get<IAsyncRelayCommand>(shell.DataContext, "NavigateCommand").ExecuteAsync(registry.Navigation[0]);
        Assert.NotNull(Get<FrameworkElement?>(shell.DataContext, "Content"));
        await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Equal(Visibility.Collapsed, ((UIElement)shell.FindName("EmptyWorkspace")!).Visibility);
        registration.Dispose();
        registration.Dispose();
        Assert.Empty(registry.Navigation);
        Assert.Null(Get<FrameworkElement?>(shell.DataContext, "Content"));
        await shell.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.Equal(Visibility.Visible, ((UIElement)shell.FindName("EmptyWorkspace")!).Visibility);
        await shell.DisposeAsync();
        shell.Close();
    });
    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Mosaic.sln"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate Mosaic.sln.");
    }
    private static ResourceDictionary LoadTheme()
    {
        var uri = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Theme.xaml", UriKind.Relative);
        var theme = Assert.IsType<ResourceDictionary>(Application.LoadComponent(uri));
        // 运行时由 MosaicThemeManager 把调色板合并进应用资源；Theme.xaml 本身只放样式，
        // 不再内嵌一份浅色画刷副本。测试单独加载主题时必须按同样的组合方式补上浅色调色板，
        // 否则 DynamicResource 会解析到其他用例残留在应用资源里的深色画刷。
        theme.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Mosaic.Presentation.Wpf;component/Themes/Palettes/Light.xaml", UriKind.Relative)
        });
        return theme;
    }
    private static void Arrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }
    private static double ContrastRatio(Color first, Color second)
    {
        var lighter = Math.Max(Luminance(first), Luminance(second));
        var darker = Math.Min(Luminance(first), Luminance(second));
        return (lighter + 0.05) / (darker + 0.05);
    }
    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var normalized = value / 255d;
            return normalized <= 0.04045 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
    }
    [Fact]
    public Task Calendar_marks_today_with_a_prominent_badge() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        // 徽标文案直接复用日历「今天」按钮的本地化键；这里校验词典与视图结构，避免并行测试改动全局语言状态。
        Assert.Equal("今天", TaskLocalization.Dictionary(false)["Tasks.Calendar.Today"]);
        var api = new Api();
        var page = await Page(api, new());
        await page.Controller.InitializeAsync();
        try
        {
            var model = page.View.DataContext!;
            var view = new TaskCalendarView { DataContext = model };
            view.Resources.MergedDictionaries.Add(LoadTheme());
            Arrange(view, 1100, 800);
            var badges = FindVisualChildren<Border>(view).Where(border => border.Name == "TodayBadge").ToList();
            Assert.Equal(42, badges.Count);
            var today = Assert.Single(badges, badge => badge.Visibility == Visibility.Visible);
            Assert.True((bool)today.DataContext.GetType().GetProperty("IsToday")!.GetValue(today.DataContext)!);
            Assert.Single(FindVisualChildren<TextBlock>(today));
            Assert.Same(view.FindResource(MosaicTheme.AccentBrushKey), today.Background);
            // 今天单元格本身也需要醒目的强调描边，而不只靠小徽标。
            var cell = FindVisualChildren<Border>(view).Single(border =>
                AutomationProperties.GetAutomationId(border) == (string)today.DataContext.GetType().GetProperty("DayAutomationId")!.GetValue(today.DataContext)!);
            Assert.Equal(new Thickness(2), cell.BorderThickness);
            Assert.Same(view.FindResource(MosaicTheme.AccentBrushKey), cell.BorderBrush);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    [Fact]
    public Task Integer_row_typing_marks_dirty_and_invalid_text_reports_error() => Sta.Run(() =>
    {
        var rowType = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingRow")!;
        var definition = new SettingDefinition(
            "tasks.title.maxCharacters", "tasks-core", "Title", "Description",
            SettingValueKind.Integer, 200, 1, 1000, null,
            SettingsGroup.Tasks, SettingCategory.Advanced, SettingApplyMode.Restart, SettingPersistence.UserSettings);
        var row = Activator.CreateInstance(rowType, definition, 200)!;
        var textValue = rowType.GetProperty("TextValue")!;
        var isDirty = rowType.GetProperty("IsDirty")!;
        var error = rowType.GetProperty("Error")!;

        textValue.SetValue(row, "50");
        Assert.True((bool)isDirty.GetValue(row)!);
        Assert.Null(error.GetValue(row));

        textValue.SetValue(row, "12a");
        Assert.Equal("请输入整数。", error.GetValue(row));
        Assert.True((bool)isDirty.GetValue(row)!);

        textValue.SetValue(row, "200");
        Assert.Null(error.GetValue(row));
        Assert.False((bool)isDirty.GetValue(row)!);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Tasks_ui_module_registers_definitions_including_text_overrides() => Sta.Run(async () =>
    {
        var settings = new SettingsCore();
        var module = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), settings));
        await module.ActivateAsync();
        var source = Assert.Single(settings.Sources);
        Assert.Equal("tasks-ui", source.ModuleId);
        Assert.Equal(26, source.Definitions.Count);
        var floating = Assert.Single(source.Definitions, definition => definition.Id == "tasks.floating.allowNotesEditing");
        Assert.Equal(SettingsGroup.FloatingWindows, floating.Group);
        Assert.Equal(false, floating.DefaultValue);
        Assert.Equal(SettingPreviewMode.Reversible, floating.PreviewMode);
        Assert.All(source.Definitions, item => Assert.Equal("tasks-ui", item.ModuleId));
        Assert.Contains(source.Definitions, item => item.Id == "ui.text.emptyAllTitle");
        Assert.Contains(source.Definitions, item => item.Id == "ui.text.restoredSuccess");
        Assert.Contains(source.Definitions, item => item.Id == "tasks.button.minHeight");
        await module.StopAsync();
        Assert.Empty(settings.Sources);
    });

    [Fact]
    public Task Task_page_created_after_preview_replays_runtime_values_and_discard_replays_saved_values() => Sta.Run(async () =>
    {
        var repository = new TestSettingsRepository();
        await using var settings = new SettingsModule(new(repository));
        await using var tasks = new TasksUiModule(new(new Api(), new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), settings.Api));
        await tasks.ActivateAsync();
        var model = CreateSettingsViewModel(settings.Api, new Dialogs()); await Initialize(model);
        try
        {
            Set(model, "ShowAdvanced", true);
            var row = VisibleRows(model).Cast<object>().Single(item => Get<string>(item, "Id") == "tasks.layout.editorPaneWidth");
            Set(row, "TextValue", "600");
            await (Task)model.GetType().GetMethod("DrainPreviewAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(model, null)!;
            Assert.Equal(0, repository.Writes);
            var first = tasks.Views[0].Factory.Create(); await first.Controller.InitializeAsync();
            Assert.Equal(600, Get<double>(first.View.DataContext, "EditorPaneWidth")); await first.Controller.DisposeAsync();
            await Get<IAsyncRelayCommand>(model, "DiscardCommand").ExecuteAsync(null);
            var second = tasks.Views[0].Factory.Create(); await second.Controller.InitializeAsync();
            Assert.Equal(480, Get<double>(second.View.DataContext, "EditorPaneWidth")); await second.Controller.DisposeAsync();
        }
        finally { await ((IPageController)model).DisposeAsync(); }
    });

    [Fact]
    public Task Settings_editors_reflow_and_save_bar_remains_outside_the_scroll_area() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions };
        var module = new SettingsUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        await module.ActivateAsync();
        var page = Assert.Single(module.Views).Factory.Create();
        page.View.Resources.MergedDictionaries.Add(LoadTheme());
        try
        {
            await page.Controller.InitializeAsync();
            var model = page.View.DataContext;
            var row = VisibleRows(model)[0]!;
            var actionBar = Assert.IsType<Border>(page.View.FindName("SettingsActionBar"));
            page.View.Measure(new Size(760, 620));
            page.View.Arrange(new Rect(0, 0, 760, 620));
            page.View.UpdateLayout();
            Assert.Equal(Visibility.Collapsed, actionBar.Visibility);
            Set(row, "ChoiceValue", "Dark");
            Assert.Equal(Visibility.Visible, actionBar.Visibility);
            foreach (var width in new[] { 760d, 1100d })
            {
                page.View.Measure(new Size(width, 620));
                page.View.Arrange(new Rect(0, 0, width, 620));
                page.View.UpdateLayout();
                Assert.Equal(width < 900, Get<bool>(page.View, "IsCompact"));
                var footer = Assert.IsType<Border>(page.View.FindName("SettingsActionBar"));
                var scroll = Assert.IsType<ScrollViewer>(page.View.FindName("SettingsScrollViewer"));
                Assert.True(footer.ActualHeight >= 64);
                Assert.True(footer.TranslatePoint(new Point(0, footer.ActualHeight), page.View).Y <= 620.5);
                Assert.DoesNotContain(footer, FindVisualChildren<Border>(scroll));
                Assert.Equal(2, FindVisualChildren<ComboBox>(page.View).Count());
                foreach (var combo in FindVisualChildren<ComboBox>(page.View))
                {
                    var position = combo.TranslatePoint(new Point(), page.View);
                    Assert.True(position.X >= 0 && position.X + combo.ActualWidth <= width + 0.5);
                    Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(combo)));
                }
            }
            Assert.StartsWith("1 项修改尚未保存", Get<string>(model, "ChangesLabel"));
            await Get<IAsyncRelayCommand>(model, "DiscardCommand").ExecuteAsync(null);
            Assert.Equal(Visibility.Collapsed, actionBar.Visibility);
            Set(row, "ChoiceValue", "Light");
            Assert.Equal(Visibility.Visible, actionBar.Visibility);
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.Equal(Visibility.Collapsed, actionBar.Visibility);
        }
        finally
        {
            await page.Controller.DisposeAsync();
            await module.DisposeAsync();
        }
    });

    [Fact]
    public Task Attachment_limit_text_follows_the_settings_language() => Sta.Run(async () =>
    {
        var definition = new SettingDefinition(
            "tasks.attachments.maxFileMegabytes", "tasks-core", "附件大小上限", "单个附件允许的最大体积（MB）",
            SettingValueKind.Integer, 50, 1, 500, null, SettingsGroup.Tasks, SettingCategory.Normal,
            SettingApplyMode.Immediate, SettingPersistence.UserSettings, "仅影响新添加的附件",
            DisplayNameKey: "Settings.Setting.AttachmentMaxSize", DescriptionKey: "Settings.Setting.AttachmentMaxSize.Description");
        var api = new SettingsApi { Definitions = [definition] };
        await using var module = new SettingsUiModule(new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics()));
        var originalLanguage = MosaicLocalizationManager.Current;
        await module.ActivateAsync();
        var page = Assert.Single(module.Views).Factory.Create();
        try
        {
            await page.Controller.InitializeAsync();
            var row = Assert.Single(VisibleRows(page.View.DataContext).Cast<object>());

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);
            Assert.Equal("Attachment size limit", Get<string>(row, "DisplayName"));
            Assert.Equal("Maximum size of a single attachment (MB)", Get<string>(row, "Description"));
            Assert.Equal("Applies only to newly added attachments.", Get<string>(row, "Warning"));

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            Assert.Equal("附件大小上限", Get<string>(row, "DisplayName"));
            Assert.Equal("单个附件允许的最大体积（MB）", Get<string>(row, "Description"));
            Assert.Equal("仅影响新添加的附件", Get<string>(row, "Warning"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
            MosaicLocalizationManager.SetLanguage(originalLanguage);
        }
    });

    [Fact]
    public Task Normal_settings_remain_editable_and_advanced_mode_keeps_the_same_rows() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions };
        var model = CreateSettingsViewModel(api, new Dialogs());
        await Initialize(model);
        var row = VisibleRows(model)[0]!;
        Set(row, "ChoiceValue", "Dark");
        Assert.True(Get<IAsyncRelayCommand>(model, "SaveCommand").CanExecute(null));
        Set(model, "ShowAdvanced", true);
        Assert.Contains(row, VisibleRows(model).Cast<object>());
        Set(model, "ShowAdvanced", false);
        Assert.Same(row, VisibleRows(model)[0]);
        Assert.Equal("Dark", Get<string>(row, "ChoiceValue"));
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Single(Assert.Single(api.SaveCalls));
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Advanced_dirty_input_survives_mode_and_section_changes_without_a_prompt() => Sta.Run(async () =>
    {
        var dialogs = new Dialogs();
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions.ToArray() };
        var model = CreateSettingsViewModel(api, dialogs); await Initialize(model);
        Set(model, "ShowAdvanced", true);
        var row = VisibleRows(model).Cast<object>().Single(item => Get<string>(item, "Id") == "shell.page.marginLeft");
        Set(row, "TextValue", "48"); Set(model, "ShowAdvanced", false);
        Assert.False(Get<bool>(model, "ShowAdvanced")); Assert.Equal(0, dialogs.UnsavedPrompts);
        Assert.True(Get<bool>(model, "HasChanges"));
        Set(model, "ShowAdvanced", true);
        var appearance = Enum.Parse(Get<object>(model, "SelectedSection").GetType(), "Appearance");
        await Get<IAsyncRelayCommand>(model, "SelectSectionCommand").ExecuteAsync(appearance);
        Assert.Equal("Appearance", Get<object>(model, "SelectedSection").ToString());
        Assert.Equal("48", Get<string>(row, "TextValue")); Assert.Equal(0, dialogs.UnsavedPrompts);
        Assert.Contains("1", Get<string>(model, "ChangesLabel"));
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Section_reset_stages_defaults_without_writing_until_save() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions,
            Values = new Dictionary<string, object?> { ["appearance.theme"] = "Dark", ["ui.language"] = "English" } };
        var model = CreateSettingsViewModel(api, new Dialogs()); await Initialize(model);
        await Get<IAsyncRelayCommand>(model, "ResetSectionCommand").ExecuteAsync(null);
        Assert.Empty(api.ResetCalls); Assert.Empty(api.SaveCalls);
        Assert.True(Get<bool>(model, "HasChanges"));
        await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
        Assert.Equal(new[] { "appearance.theme", "ui.language" }, Assert.Single(api.SaveCalls).Keys.Order().ToArray());
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Appearance_section_lists_theme_language_and_shell_layout_rows() => Sta.Run(async () =>
    {
        var api = new SettingsApi
        {
            Definitions = new ShellSettingSource().Definitions.ToArray()
        };
        var model = CreateSettingsViewModel(api, new Dialogs());
        await Initialize(model);
        SetProperty(model, "ShowAdvanced", true);
        SetProperty(model, "SelectedSection", Enum.Parse(Get<object>(model, "SelectedSection").GetType(), "Appearance"));
        var ids = RowIds(model);
        Assert.Equal(6, ids.Count);
        Assert.Contains("appearance.theme", ids);
        Assert.Contains("ui.language", ids);
        Assert.Contains("shell.page.marginLeft", ids);
        Assert.DoesNotContain("shell.sidebar.fullWidth", ids);
        Assert.DoesNotContain("shell.window.minWidth", ids);
        Assert.DoesNotContain("tasks.confirmDelete", ids);
        Assert.DoesNotContain("startup.width", ids);
    });

    [Fact]
    public Task Definitions_hidden_from_the_editor_never_enter_rows_counts_or_resets() => Sta.Run(async () =>
    {
        // Same shape as auth.serverUrl: registered with the settings core and saved by its module,
        // but the generic editor must not show an input or reset the stored value.
        SettingDefinition hidden = new("auth.serverUrl", "auth-core", "账号服务器地址", "hidden",
            SettingValueKind.String, "", null, null, null, SettingsGroup.AccountsAndBackup, SettingCategory.Normal,
            SettingApplyMode.Immediate, SettingPersistence.UserSettings, ShowInSettings: false);
        var api = new SettingsApi
        {
            Definitions = [.. new ShellSettingSource().Definitions, hidden],
            Values = new Dictionary<string, object?> { ["appearance.theme"] = "Dark" }
        };
        var model = CreateSettingsViewModel(api, new Dialogs()); await Initialize(model);
        try
        {
            Assert.Contains(hidden, api.Definitions);
            Assert.DoesNotContain("auth.serverUrl", RowIds(model));
            Set(model, "ShowAdvanced", true);
            Assert.DoesNotContain("auth.serverUrl", RowIds(model));

            await Get<IAsyncRelayCommand>(model, "ResetAllCommand").ExecuteAsync(null);
            Assert.True(Get<bool>(model, "HasChanges"));
            await Get<IAsyncRelayCommand>(model, "SaveCommand").ExecuteAsync(null);
            Assert.DoesNotContain("auth.serverUrl", Assert.Single(api.SaveCalls).Keys);
        }
        finally { await ((IPageController)model).DisposeAsync(); }
    });

    [Fact]
    public Task Show_advanced_reveals_all_rows_in_current_section_and_notifies_visibility() => Sta.Run(async () =>
    {
        var api = new SettingsApi
        {
            Definitions = new ShellSettingSource().Definitions.ToArray()
        };
        var model = CreateSettingsViewModel(api, new Dialogs());
        var notified = new List<string>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => notified.Add(e.PropertyName!);
        await Initialize(model);
        Assert.Equal(2, RowIds(model).Count);
        Assert.Equal("Appearance", Get<object>(model, "SelectedSection").ToString());
        Assert.Single(Get<IList>(model, "Sections"));

        SetProperty(model, "SelectedSection", Enum.Parse(Get<object>(model, "SelectedSection").GetType(), "Appearance"));
        SetProperty(model, "ShowAdvanced", true);
        Assert.Equal(6, RowIds(model).Count);
        Assert.Contains("HasVisibleRows", notified);
        Assert.Contains("HasRows", notified);
        Assert.Contains("EmptyMessage", notified);
    });

    [Fact]
    public Task Switching_to_a_contributed_page_hides_section_chrome_and_back_restores_it() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions.ToArray() };
        var sectionType = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsSection")!;
        var registry = new SettingsPageRegistry();
        registry.Register(new SettingsPageContribution("AccountsAndBackup", "accounts.page",
            new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController()))));
        var model = Activator.CreateInstance(
            typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!,
            api, new Dialogs(), registry)!;
        var notified = new List<string>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => notified.Add(e.PropertyName!);
        await Initialize(model);
        Assert.True(Get<bool>(model, "HasSettingsSectionContent"));

        await Get<IAsyncRelayCommand>(model, "SelectSectionCommand").ExecuteAsync(Enum.Parse(sectionType, "AccountsAndBackup"));
        Assert.True(Get<bool>(model, "HasSelectedPage"));
        Assert.False(Get<bool>(model, "HasSettingsSectionContent"));
        Assert.Contains("HasSelectedPage", notified);
        Assert.Contains("HasSettingsSectionContent", notified);

        notified.Clear();
        await Get<IAsyncRelayCommand>(model, "SelectSectionCommand").ExecuteAsync(Enum.Parse(sectionType, "Appearance"));
        Assert.False(Get<bool>(model, "HasSelectedPage"));
        Assert.True(Get<bool>(model, "HasSettingsSectionContent"));
        Assert.Contains("HasSelectedPage", notified);
        Assert.Contains("HasSettingsSectionContent", notified);
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Section_navigation_stays_enabled_while_a_page_initializes() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions.ToArray() };
        var sectionType = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsSection")!;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new GatedPageController(gate.Task);
        var registry = new SettingsPageRegistry();
        registry.Register(new SettingsPageContribution("AccountsAndBackup", "accounts.page",
            new InlinePageFactory(() => new ViewPage(new UserControl(), controller))));
        var model = Activator.CreateInstance(
            typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!,
            api, new Dialogs(), registry)!;
        await Initialize(model);
        var command = Get<IAsyncRelayCommand>(model, "SelectSectionCommand");
        var account = Enum.Parse(sectionType, "AccountsAndBackup");
        var appearance = Enum.Parse(sectionType, "Appearance");

        var pending = command.ExecuteAsync(account);
        await controller.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(command.CanExecute(appearance));
        Assert.False(Get<bool>(model, "HasSelectedPage"));

        gate.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(Get<bool>(model, "HasSelectedPage"));
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Settings_header_and_sections_stay_aligned_when_switching_to_contributed_pages() => Sta.Run(async () =>
    {
        var registry = new SettingsPageRegistry();
        foreach (var section in new[] { "AccountsAndBackup", "Maintenance" })
        {
            registry.Register(new SettingsPageContribution(section, section + ".page",
                new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController()))));
        }
        await using var module = new SettingsUiModule(new(
            new SettingsApi { Definitions = new ShellSettingSource().Definitions.ToArray() },
            new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), registry));
        await module.ActivateAsync();
        var page = Assert.Single(module.Views).Factory.Create();
        var view = page.View;
        view.Resources.MergedDictionaries.Add(LoadTheme());
        try
        {
            await page.Controller.InitializeAsync();
            var model = view.DataContext;
            var command = Get<IAsyncRelayCommand>(model, "SelectSectionCommand");
            var subtitle = Assert.IsType<TextBlock>(view.FindName("SubtitleText"));
            var modeBar = Assert.IsType<Border>(view.FindName("ModeBar"));
            var root = Assert.IsType<Grid>(modeBar.Parent);
            var sections = Assert.Single(root.Children.OfType<Grid>());
            // 分区导航外包一层圆角卡片（SettingsNavigationCard），内部仍是原来的 DockPanel 列表。
            var navigationCard = Assert.IsType<Border>(page.View.FindName("SettingsNavigationCard"));
            Assert.Contains(navigationCard, sections.Children.OfType<Border>());
            var navigation = Assert.Single(FindVisualChildren<DockPanel>(navigationCard));
            var content = Assert.Single(sections.Children.OfType<Border>(), border => !ReferenceEquals(border, navigationCard));

            async Task Select(string section, bool hasPage)
            {
                var button = Assert.Single(FindVisualChildren<Button>(navigation),
                    candidate => candidate.CommandParameter?.ToString() == section);
                Assert.Same(command, button.Command);
                Assert.True(command.CanExecute(button.CommandParameter));
                await command.ExecuteAsync(button.CommandParameter);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                Assert.Equal(section, Get<object>(model, "SelectedSection").ToString());
                Assert.Equal(hasPage, Get<bool>(model, "HasSelectedPage"));
            }

            view.Measure(new Size(860, 620));
            view.Arrange(new Rect(0, 0, 860, 620));
            view.UpdateLayout();
            await Select("Appearance", false);
            var navigationTop = navigation.TranslatePoint(new Point(), view).Y;
            var contentTop = content.TranslatePoint(new Point(), view).Y;
            Assert.True(contentTop > modeBar.TranslatePoint(new Point(), view).Y);

            foreach (var (section, hasPage) in new[] { ("AccountsAndBackup", true), ("Maintenance", true), ("Appearance", false) })
            {
                await Select(section, hasPage);
                Assert.Equal(navigationTop, navigation.TranslatePoint(new Point(), view).Y);
                Assert.Equal(contentTop, content.TranslatePoint(new Point(), view).Y);
                Assert.Equal(Visibility.Visible, subtitle.Visibility);
                // 模块贡献页隐藏通用「高级设置」栏，但保留占位高度，导航与内容坐标不变。
                Assert.Equal(hasPage ? Visibility.Hidden : Visibility.Visible, modeBar.Visibility);
                Assert.True(modeBar.ActualHeight > 0);
            }
        }
        finally { await page.Controller.DisposeAsync(); }
    });

    [Fact]
    public Task Direct_section_assignment_onto_a_page_section_notifies_settings_chrome_visibility() => Sta.Run(async () =>
    {
        var api = new SettingsApi { Definitions = new ShellSettingSource().Definitions.ToArray() };
        var sectionType = typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsSection")!;
        var registry = new SettingsPageRegistry();
        registry.Register(new SettingsPageContribution("Maintenance", "maintenance.page",
            new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController()))));
        var model = Activator.CreateInstance(
            typeof(SettingsUiModule).Assembly.GetType("Mosaic.Settings.Wpf.Internal.SettingsViewModel")!,
            api, new Dialogs(), registry)!;
        var notified = new List<string>();
        ((INotifyPropertyChanged)model).PropertyChanged += (_, e) => notified.Add(e.PropertyName!);
        await Initialize(model);
        Assert.True(Get<bool>(model, "HasSettingsSectionContent"));

        SetProperty(model, "SelectedSection", Enum.Parse(sectionType, "Maintenance"));
        Assert.False(Get<bool>(model, "HasSettingsSectionContent"));
        Assert.Contains("HasSettingsSectionContent", notified);
        Assert.Contains("SelectedPage", notified);
        await ((IPageController)model).DisposeAsync();
    });

    [Fact]
    public Task Ctrl_multi_select_hides_the_single_task_editor_and_batch_archive_uses_latest_items() => Sta.Run(async () =>
    {
        // 回归：Ctrl 加选进入多选后，任务详情区不再显示单个任务详情，改显示多选操作面板；
        // 批量归档逐条调用 API，且列表刷新后多选集合被替换为新容器实例（Revision 随之更新）。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var taskA = new TaskItemDto(Guid.NewGuid(), "任务A", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var taskB = new TaskItemDto(Guid.NewGuid(), "任务B", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var revisions = new Dictionary<Guid, int> { [taskA.Id] = 1, [taskB.Id] = 1 };
        var archivedFlags = new Dictionary<Guid, bool> { [taskA.Id] = false, [taskB.Id] = false };
        var api = new Api();
        api.Query = query => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(
            (IReadOnlyList<TaskItemDto>)revisions
                .OrderBy(pair => pair.Key == taskA.Id ? 0 : 1)
                .Where(pair => query.ArchiveScope == TaskArchiveScope.All
                    || archivedFlags[pair.Key] == (query.ArchiveScope == TaskArchiveScope.Archived))
                .Select(pair => new TaskItemDto(
                    pair.Key,
                    pair.Key == taskA.Id ? "任务A" : "任务B",
                    "",
                    false,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    pair.Value)
                {
                    ArchivedAtUtc = archivedFlags[pair.Key] ? DateTimeOffset.UtcNow : null,
                })
                .ToArray()));
        var archivedRequests = new List<SetTaskArchivedRequest>();
        api.Archive = request =>
        {
            archivedRequests.Add(request);
            revisions[request.Id] += 1;
            archivedFlags[request.Id] = request.IsArchived;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(new TaskItemDto(
                request.Id, "x", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, revisions[request.Id])
            {
                ArchivedAtUtc = request.IsArchived ? DateTimeOffset.UtcNow : null,
            }));
        };
        var page = await Page(api, new Dialogs());
        try
        {
            await page.Controller.InitializeAsync();
            var view = page.View;
            view.Resources.MergedDictionaries.Add(LoadTheme());
            var model = view.DataContext!;
            Arrange(view, 1100, 780);

            var listBox = Assert.IsType<ListBox>(view.FindName("TaskListBox"));
            // Extended：点击全量拦截下与 Single 行为一致，但容器 IsSelected 可多行并存，
            // Single 模式会让多选叠加高亮互清（0.17.11 回归）。
            Assert.Equal(SelectionMode.Extended, listBox.SelectionMode);
            var contextMenu = Assert.IsType<ContextMenu>(listBox.ContextMenu);
            Assert.Equal(4, contextMenu.Items.OfType<MenuItem>().Count());
            Assert.Equal(["Edit", "Toggle", "Archive", "Delete"],
                contextMenu.Items.OfType<MenuItem>().Select(item => item.Tag as string));
            var items = Items(model).ToArray();
            Assert.Equal(2, items.Length);
            var multiPane = Assert.IsType<Border>(view.FindName("MultiSelectPane"));
            var multiList = Assert.IsType<Grid>(view.FindName("TaskListPane"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal(Visibility.Collapsed, multiPane.Visibility);

            // 右键菜单定位：右键只切到该任务为单选，不打开编辑器。
            var selectForContext = model.GetType().GetMethod("SelectForContextMenu")!;
            selectForContext.Invoke(model, [items[0]]);
            Assert.Same(items[0], Get<object>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            selectForContext.Invoke(model, [items[1]]);
            Assert.Same(items[1], Get<object>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            model.GetType().GetProperty("SelectedItem")!.SetValue(model, null);
            Assert.False(Get<bool>(model, "IsEditorOpen"));

            var toggle = model.GetType().GetMethod("ToggleSelection")!;
            // Ctrl 加选第一项：进入多选，任务编辑器不再常驻，多选面板在右侧显示。
            Assert.True((bool)toggle.Invoke(model, [items[0]])!);
            Arrange(view, 1100, 780);
            Assert.True(Get<bool>(model, "HasMultiSelection"));
            Assert.Equal("已选 1 项", Get<string>(model, "SelectionSummary"));
            Assert.Equal("归档 1 项", Get<string>(model, "SelectionArchiveLabel"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal(Visibility.Visible, multiPane.Visibility);
            Assert.Equal(Visibility.Visible, multiList.Visibility);
            Assert.Single((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));
            view.UpdateLayout();
            Assert.True(listBox.SelectedItems.Contains(items[0]));

            // Ctrl 加选第二项；两项的容器高亮必须同时保持（0.17.11 回归：Single 模式下
            // 容器 IsSelected 独占互清，只剩最后加选的一行高亮）。
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);
            Assert.Equal(2, ((System.Collections.ICollection)Get<object>(model, "SelectedTasks")).Count);
            view.UpdateLayout();
            var container0 = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromItem(items[0]));
            var container1 = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromItem(items[1]));
            Assert.True(container0.IsSelected);
            Assert.True(container1.IsSelected);
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);
            view.UpdateLayout();
            Assert.Single((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));

            // 加选第二项后批量归档 A+B：列表刷新后多选集合被裁剪清空。
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);
            var archiveSelection = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("ArchiveSelectionCommand")!.GetValue(model));
            await archiveSelection.ExecuteAsync(null);
            Assert.Equal(2, archivedRequests.Count);
            Assert.All(archivedRequests, request => Assert.Equal(1, request.ExpectedRevision));
            Assert.Empty((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));
            Assert.False(Get<bool>(model, "HasMultiSelection"));
            Arrange(view, 1100, 780);
            Assert.False(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal(Visibility.Collapsed, multiPane.Visibility);

            // 恢复后回到列表：重新加选仍在列表中的 B，再次归档应携带刷新后的最新 Revision（实例替换）。
            archivedFlags[taskA.Id] = false;
            archivedFlags[taskB.Id] = false;
            var load = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("LoadCommand")!.GetValue(model));
            await load.ExecuteAsync(null);
            var refreshed = Items(model).ToArray();
            Assert.Equal(2, refreshed.Length);
            Assert.True((bool)toggle.Invoke(model, [refreshed[1]])!);
            await archiveSelection.ExecuteAsync(null);
            var last = Assert.Single(archivedRequests.Skip(2));
            Assert.Equal(taskB.Id, last.Id);
            Assert.Equal(2, last.ExpectedRevision);
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    [Fact]
    public Task Plain_click_during_multi_select_returns_to_single_selection_and_opens_editor() => Sta.Run(async () =>
    {
        // 回归：多选期间无 Ctrl 的点击必须回到纯单选——清空多选并打开被点任务的详情，
        // 不能沿用旧的“多选期间吞掉 SelectedItem 赋值”行为（0.17.11）。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var taskA = new TaskItemDto(Guid.NewGuid(), "任务A", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var taskB = new TaskItemDto(Guid.NewGuid(), "任务B", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success((IReadOnlyList<TaskItemDto>)[taskA, taskB]));
        var page = await Page(api, new Dialogs());
        try
        {
            await page.Controller.InitializeAsync();
            var view = page.View;
            view.Resources.MergedDictionaries.Add(LoadTheme());
            var model = view.DataContext!;
            Arrange(view, 1100, 780);
            var listBox = Assert.IsType<ListBox>(view.FindName("TaskListBox"));
            var multiPane = Assert.IsType<Border>(view.FindName("MultiSelectPane"));
            var items = Items(model).ToArray();

            var toggle = model.GetType().GetMethod("ToggleSelection")!;
            Assert.True((bool)toggle.Invoke(model, [items[0]])!);
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);
            Assert.True(Get<bool>(model, "HasMultiSelection"));
            Assert.Null(Get<object>(model, "SelectedItem"));
            Assert.False(Get<bool>(model, "IsEditorOpen"));

            // 无 Ctrl 点击任务A：退出多选，A 成为单选项并打开其详情。
            SetProperty(model, "SelectedItem", items[0]);
            await Task.Delay(120);
            Arrange(view, 1100, 780);
            Assert.False(Get<bool>(model, "HasMultiSelection"));
            Assert.Empty((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));
            Assert.Same(items[0], Get<object>(model, "SelectedItem"));
            var current = Assert.IsType<TaskItemDto>(Get<object>(Get<object>(model, "Editor"), "Current"));
            Assert.Equal(taskA.Id, current.Id);
            Assert.True(Get<bool>(model, "IsEditorOpen"));
            Assert.Equal(Visibility.Visible, Assert.IsType<Grid>(view.FindName("TaskListPane")).Visibility);
            Assert.Equal(Visibility.Collapsed, multiPane.Visibility);
            Assert.Same(items[0], listBox.SelectedItem);
            view.UpdateLayout();
            Assert.False(listBox.SelectedItems.Contains(items[1]));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    [Fact]
    public Task Escape_at_view_level_clears_multi_selection() => Sta.Run(async () =>
    {
        // 回归：Esc 清空多选挂在视图级 PreviewKeyDown——焦点不在任务列表上
        // （如多选面板按钮）时也必须生效（0.17.11 前只挂在 TaskListBox 上，Esc 失效）。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var taskA = new TaskItemDto(Guid.NewGuid(), "任务A", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var taskB = new TaskItemDto(Guid.NewGuid(), "任务B", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success((IReadOnlyList<TaskItemDto>)[taskA, taskB]));
        var page = await Page(api, new Dialogs());
        try
        {
            await page.Controller.InitializeAsync();
            var view = page.View;
            var model = view.DataContext!;
            var items = Items(model).ToArray();
            var toggle = model.GetType().GetMethod("ToggleSelection")!;
            Assert.True((bool)toggle.Invoke(model, [items[0]])!);
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);
            Assert.True(Get<bool>(model, "HasMultiSelection"));

            var args = new KeyEventArgs(Keyboard.PrimaryDevice, new FakePresentationSource(), 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
                Source = view,
            };
            view.RaiseEvent(args);
            Assert.True(args.Handled);
            Assert.False(Get<bool>(model, "HasMultiSelection"));
            Assert.Empty((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    private sealed class FakePresentationSource : PresentationSource
    {
        public override Visual RootVisual { get => null!; set { } }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    [Fact]
    public Task Batch_delete_confirms_once_and_reports_each_result() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var taskA = new TaskItemDto(Guid.NewGuid(), "任务A", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3);
        var taskB = new TaskItemDto(Guid.NewGuid(), "任务B", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 4);
        var api = new Api();
        api.Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success((IReadOnlyList<TaskItemDto>)[taskA, taskB]));
        var dialogs = new Dialogs { Delete = true };
        var page = await Page(api, dialogs);
        try
        {
            await page.Controller.InitializeAsync();
            var model = page.View.DataContext!;
            var items = Items(model).ToArray();
            var toggle = model.GetType().GetMethod("ToggleSelection")!;
            Assert.True((bool)toggle.Invoke(model, [items[0]])!);
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);

            var deleteSelection = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("DeleteSelectionCommand")!.GetValue(model));
            await deleteSelection.ExecuteAsync(null);
            Assert.Equal(2, api.Deletes);
            Assert.Equal("已删除 2 项任务。", Get<string>(model, "Message"));
            Assert.Empty((System.Collections.IEnumerable)Get<object>(model, "SelectedTasks"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    [Fact]
    public Task Batch_delete_partial_failure_keeps_only_the_failed_items_selected() => Sta.Run(async () =>
    {
        // 回归：批量删除中途有一项失败时，不能按“成功项在前”的顺序裁剪多选集合，
        // 否则会保留错的对象（此处第一项失败、第二项成功，最终应只剩第一项被选中）。
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var taskA = new TaskItemDto(Guid.NewGuid(), "任务A", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3);
        var taskB = new TaskItemDto(Guid.NewGuid(), "任务B", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 4);
        var api = new Api
        {
            Query = _ => Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success((IReadOnlyList<TaskItemDto>)[taskA, taskB])),
            DeleteResult = request => request.Id == taskA.Id
                ? OperationResult.Failure(new OperationError(ErrorCodes.Conflict, "已被修改"))
                : OperationResult.Success(),
        };
        var page = await Page(api, new Dialogs { Delete = true });
        try
        {
            await page.Controller.InitializeAsync();
            var model = page.View.DataContext!;
            var items = Items(model).ToArray();
            var toggle = model.GetType().GetMethod("ToggleSelection")!;
            Assert.True((bool)toggle.Invoke(model, [items[0]])!);
            Assert.True((bool)toggle.Invoke(model, [items[1]])!);

            var deleteSelection = Assert.IsAssignableFrom<IAsyncRelayCommand>(model.GetType().GetProperty("DeleteSelectionCommand")!.GetValue(model));
            await deleteSelection.ExecuteAsync(null);
            var selected = ((IEnumerable)Get<object>(model, "SelectedTasks")).Cast<TaskListItemViewModel>().ToArray();
            var remaining = Assert.Single(selected);
            Assert.Equal(taskA.Id, remaining.Id);
            Assert.True(Get<bool>(model, "HasMultiSelection"));
            Assert.Contains("已删除 1/2 项", Get<string>(model, "Message"));
        }
        finally
        {
            await page.Controller.DisposeAsync();
        }
    });

    // 契约（WIN-SHELL）：设置值 → 主题/语言生效。直接驱动 Shell 注册的 ISettingSource，
    // 验证 appearance.theme 与 ui.language 会落到 MosaicThemeManager.Current /
    // MosaicLocalizationManager.Current，而不只停留在设置模型里。
    [Fact]
    public Task Shell_setting_values_drive_the_active_theme_and_language() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var previousLanguage = MosaicLocalizationManager.Current;
        var previousTheme = MosaicThemeManager.Current;
        // 先建一个 ShellWindow：ShellSettingsApplier 按当前窗口的调度器应用设置，
        // 避免落到进程里更早创建、已经关闭的窗口调度器上。
        var shell = new ShellWindow(new ContributionRegistry(), new Dialogs());
        try
        {
            var source = new ShellSettingSource();
            await source.ApplyAsync(new Dictionary<string, object?>
            {
                ["appearance.theme"] = "Dark",
                ["ui.language"] = "English"
            });
            Assert.Equal(MosaicThemeVariant.Dark, MosaicThemeManager.Current);
            Assert.Equal(MosaicLanguage.English, MosaicLocalizationManager.Current);
            Assert.Contains(Application.Current!.Resources.MergedDictionaries,
                dictionary => dictionary.Source?.OriginalString.EndsWith("/Dark.xaml", StringComparison.Ordinal) == true);

            await source.ApplyAsync(new Dictionary<string, object?>
            {
                ["appearance.theme"] = "Light",
                ["ui.language"] = "Chinese"
            });
            Assert.Equal(MosaicThemeVariant.Light, MosaicThemeManager.Current);
            Assert.Equal(MosaicLanguage.Chinese, MosaicLocalizationManager.Current);
            Assert.Contains(Application.Current!.Resources.MergedDictionaries,
                dictionary => dictionary.Source?.OriginalString.EndsWith("/Light.xaml", StringComparison.Ordinal) == true);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previousLanguage);
            if (Application.Current?.Resources is { } resources)
            {
                // Attach 是 Apply 的反向操作：重新挂上资源字典并把跟随系统置回 true。
                // 不能再调用 Apply(previousTheme)：那会把 _followSystem 重新钉成 false。
                MosaicThemeManager.Attach(resources);
                var followSystem = typeof(MosaicThemeManager).GetField(
                    "_followSystem",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
                Assert.True((bool)followSystem.GetValue(null)!);
            }
            await shell.DisposeAsync();
            shell.Close();
        }
    });

    // 契约（WIN-SHELL）B2：Shell 的用户可见文案只有 zh/en 两个来源，且键集必须一致
    // （docs/plugins/ui-spec.md:224）。缺键时 {StaticResource} 会在加载时抛异常，
    // 只有代码路径经 TryFindResource 才有回退，所以这里直接比对两个 xaml 的键集合。
    [Fact]
    public void Shell_localization_dictionaries_have_matching_keys()
    {
        var chinese = LoadShellDictionary("zh");
        var english = LoadShellDictionary("en");
        var chineseKeys = chinese.Keys.Cast<object>().Select(key => key.ToString()!).ToHashSet(StringComparer.Ordinal);
        var englishKeys = english.Keys.Cast<object>().Select(key => key.ToString()!).ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(chineseKeys);
        Assert.Equal(chineseKeys.OrderBy(key => key, StringComparer.Ordinal),
            englishKeys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Contains("Shell.Error.PageUnavailable", chineseKeys);
    }

    private static ResourceDictionary LoadShellDictionary(string language) =>
        (ResourceDictionary)Application.LoadComponent(
            new Uri($"/Mosaic.Shell.Wpf;component/Localization/{language}.xaml", UriKind.Relative));

    private static object? GetFieldValue(Type type, string field) =>
        type.GetField(field, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null);

    // 契约（WIN-SHELL）：注销 owner 必须同时清掉字典工厂。只删 Owners 会让工厂闭包永久驻留，
    // 每建一个 ShellWindow 累积一条。直接检查私有工厂表，避免「切语言后旧工厂不再被调用」
    // 掩盖 Factories.Remove 缺失。
    [Fact]
    public Task Disposed_localization_owner_removes_its_dictionary_factory() => Sta.Run(() =>
    {
        var factories = Assert.IsAssignableFrom<System.Collections.IDictionary>(
            GetFieldValue(typeof(MosaicLocalizationManager), "Factories"));
        const string owner = "win-shell-factory-table-probe";
        Assert.False(factories.Contains(owner));
        var registration = MosaicLocalizationManager.Register(owner,
            _ => new ResourceDictionary { ["Factory.Probe"] = "value" });
        try
        {
            Assert.True(factories.Contains(owner));
        }
        finally
        {
            registration.Dispose();
        }

        Assert.False(factories.Contains(owner));
        return Task.CompletedTask;
    });

    // 契约（WIN-SHELL）：同一 owner 重复注册时，旧句柄释放不得注销新注册。令牌守卫缺失会让
    // 旧 Dispose 把新字典从 Owners / MergedDictionaries 一起摘掉。
    [Fact]
    public Task Stale_localization_registration_does_not_remove_the_new_one() => Sta.Run(() =>
    {
        UiTestApplication.EnsureTheme();
        const string owner = "win-shell-token-probe";
        var resources = Application.Current!.Resources;
        var oldRegistration = MosaicLocalizationManager.Register(owner,
            _ => new ResourceDictionary { ["Token.Probe"] = "old" });
        var newRegistration = MosaicLocalizationManager.Register(owner,
            _ => new ResourceDictionary { ["Token.Probe"] = "new" });
        try
        {
            oldRegistration.Dispose();
            var tokens = Assert.IsAssignableFrom<System.Collections.IDictionary>(
                typeof(MosaicLocalizationManager)
                    .GetField("Tokens", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(null));
            Assert.True(tokens.Contains(owner));
            Assert.Equal("new", MosaicLocalizationManager.TryFindResource("Token.Probe"));
        }
        finally
        {
            newRegistration.Dispose();
            Assert.Null(MosaicLocalizationManager.TryFindResource("Token.Probe"));
        }
        return Task.CompletedTask;
    });

    // 契约（WIN-SHELL）：注销 owner 后切换语言不应重建该 owner 的字典。
    [Fact]
    public Task Disposed_localization_owner_is_not_rebuilt_on_language_change() => Sta.Run(() =>
    {
        UiTestApplication.EnsureTheme();
        var previousLanguage = MosaicLocalizationManager.Current;
        var builds = 0;
        var registration = MosaicLocalizationManager.Register("win-shell-leak-probe", _ =>
        {
            builds++;
            return new ResourceDictionary { ["Probe.Key"] = "probe" };
        });
        Assert.Equal(1, builds);

        registration.Dispose();

        var other = previousLanguage == MosaicLanguage.English
            ? MosaicLanguage.Chinese
            : MosaicLanguage.English;
        try
        {
            MosaicLocalizationManager.SetLanguage(other);
            Assert.Equal(1, builds);
            Assert.Null(MosaicLocalizationManager.TryFindResource("Probe.Key"));
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previousLanguage);
        }
        return Task.CompletedTask;
    });

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    private static int ReadDarkTitleBar(IntPtr hwnd)
    {
        var status = DwmGetWindowAttribute(hwnd, 20, out var value, sizeof(int));
        Assert.Equal(0, status);
        return value;
    }

    private static void ApplyWindowChrome(Window window)
    {
        var method = typeof(MosaicWindowChrome).GetMethod(
            "Apply",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        method.Invoke(null, [window]);
    }

    // 契约（WIN-SHELL）：高对比度时必须经由 MosaicWindowChrome.Apply 把 HWND 上的
    // DWMWA_USE_IMMERSIVE_DARK_MODE 从 1 写回 0。只测 ResolveDarkTitleBar 纯函数无法发现
    // Apply 开头的 early-return，所以这里建真实 Window 并读回 DWM 属性。
    [Fact]
    public Task High_contrast_apply_clears_the_real_window_dark_title_bar() => Sta.Run(() =>
    {
        UiTestApplication.EnsureTheme();
        var resources = Application.Current!.Resources;
        var window = new Window
        {
            Title = "WIN-SHELL high contrast DWM probe",
            Width = 900,
            Height = 600,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        MosaicWindowChrome.Attach(window);
        try
        {
            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            Assert.NotEqual(IntPtr.Zero, hwnd);

            MosaicThemeManager.Apply(resources, MosaicThemeVariant.Dark);
            ApplyWindowChrome(window);
            Assert.Equal(1, ReadDarkTitleBar(hwnd));

            MosaicThemeManager.Apply(resources, MosaicThemeVariant.HighContrast);
            ApplyWindowChrome(window);
            Assert.Equal(0, ReadDarkTitleBar(hwnd));
        }
        finally
        {
            MosaicWindowChrome.Detach(window);
            MosaicThemeManager.Attach(resources);
            window.Close();
        }
        return Task.CompletedTask;
    });

    // 契约（WIN-SHELL）B1：系统高对比度时必须回退标题栏，不能请求 DWM 深色模式；
    // 非高对比度下深色主题仍应请求深色标题栏。
    [Fact]
    public void High_contrast_system_never_requests_a_dark_title_bar()
    {
        var method = typeof(MosaicWindowChrome).GetMethod(
            "ResolveDarkTitleBar",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        int Resolve(bool highContrast, MosaicThemeVariant variant) =>
            (int)method.Invoke(null, [highContrast, variant])!;

        Assert.Equal(0, Resolve(true, MosaicThemeVariant.Dark));
        Assert.Equal(0, Resolve(true, MosaicThemeVariant.HighContrast));
        Assert.Equal(0, Resolve(false, MosaicThemeVariant.Light));
        Assert.Equal(1, Resolve(false, MosaicThemeVariant.Dark));
    }

    // 契约（WIN-SHELL）B2：导航到未注册页面时，提示文案跟随 ui.language，而不是固定中文。
    [Fact]
    public Task Missing_page_message_follows_the_ui_language() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var previousLanguage = MosaicLocalizationManager.Current;
        var dialogs = new Dialogs();
        var shell = new ShellWindow(new ContributionRegistry(), dialogs);
        try
        {
            await shell.InitializeAsync();

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.English);
            await Get<IAsyncRelayCommand<string?>>(shell.DataContext, "NavigateToViewCommand")
                .ExecuteAsync("missing.view");
            Assert.Equal("This page isn't available right now.", dialogs.LastError);

            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
            await Get<IAsyncRelayCommand<string?>>(shell.DataContext, "NavigateToViewCommand")
                .ExecuteAsync("missing.view");
            Assert.Equal("该页面暂不可用。", dialogs.LastError);
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(previousLanguage);
            await shell.DisposeAsync();
            shell.Close();
        }
    });

    // R2-2：驻留守卫的回归。ShutdownCoordinator.ShouldParkAsync 直接委托
    // ShellWindow.CanCloseAsync（驻留分支只经这一个入口判定），这里用假页面控制器
    // 断言守卫的判定：页面拒绝离开 → false（不得驻留）；页面放行 → true。
    [Fact]
    public Task Park_guard_follows_the_current_page_leave_decision() => Sta.Run(async () =>
    {
        UiTestApplication.EnsureTheme();
        var registry = new ContributionRegistry();
        var controller = new StubPageController();
        using var registration = registry.Register(
            [new NavigationItem("guard.page", "Guard", "guard", "guard.view", 0, IsDefault: true)],
            [new ViewContribution("guard.view", new InlinePageFactory(() => new ViewPage(new Border(), controller)))]);
        var shell = new ShellWindow(registry, new Dialogs());
        try
        {
            await shell.InitializeAsync();
            controller.Leave = false;
            Assert.False(await shell.CanCloseAsync());
            controller.Leave = true;
            Assert.True(await shell.CanCloseAsync());
        }
        finally
        {
            await shell.DisposeAsync();
            shell.Close();
        }
    });

    [Fact]
    public Task Shell_restores_last_clicked_navigation_page_and_persists_changes() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        using var registration = registry.Register(
            [
                new NavigationItem("tasks.navigation", "任务", "check-square", "tasks.list", 100, "Tasks.Navigation", IsDefault: true),
                new NavigationItem("settings.navigation", "设置", "settings", "settings.home", 900, "Settings.Navigation")
            ],
            [
                new ViewContribution("tasks.list", new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController()))),
                new ViewContribution("settings.home", new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController())))
            ]);
        var settings = new SettingsCore();
        // 上次点击的是设置页：启动直接恢复设置页而不是默认任务页，且恢复本身不重复写偏好。
        settings.Values["shell.navigation.lastView"] = "settings.home";
        var shell = new ShellWindow(registry, new Dialogs(), settings);
        shell.Resources.MergedDictionaries.Add(LoadTheme());
        await shell.InitializeAsync();
        Assert.Equal("settings.navigation", Get<string?>(shell.DataContext, "CurrentNavigationId"));
        Assert.NotNull(Get<FrameworkElement?>(shell.DataContext, "Content"));
        Assert.Empty(settings.Preferences);

        // 点击任务页后记录新的页面，下一次启动恢复到任务页。
        var model = shell.DataContext;
        await Get<IAsyncRelayCommand<NavigationItem>>(model, "NavigateCommand")
            .ExecuteAsync(Get<IReadOnlyList<NavigationItem>>(model, "Navigation")[0]);
        Assert.Equal(("shell", "shell.navigation.lastView", (object?)"tasks.list"), Assert.Single(settings.Preferences));
        Assert.Equal("tasks.list", settings.Values["shell.navigation.lastView"]);
        Assert.Equal("tasks.navigation", Get<string?>(model, "CurrentNavigationId"));
        await shell.DisposeAsync(); shell.Close();

        var restarted = new ShellWindow(registry, new Dialogs(), settings);
        restarted.Resources.MergedDictionaries.Add(LoadTheme());
        await restarted.InitializeAsync();
        Assert.Equal("tasks.navigation", Get<string?>(restarted.DataContext, "CurrentNavigationId"));
        Assert.NotNull(Get<FrameworkElement?>(restarted.DataContext, "Content"));
        // 启动恢复命中已保存值，不再产生新的写入。
        Assert.Single(settings.Preferences);
        await restarted.DisposeAsync(); restarted.Close();
    });

    [Fact]
    public Task Shell_restores_direct_view_and_falls_back_when_saved_view_is_unavailable() => Sta.Run(async () =>
    {
        var registry = new ContributionRegistry();
        using var registration = registry.Register(
            [new NavigationItem("tasks.navigation", "任务", "check-square", "tasks.list", 100, "Tasks.Navigation", IsDefault: true)],
            [
                new ViewContribution("tasks.list", new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController()))),
                new ViewContribution("account.page", new InlinePageFactory(() => new ViewPage(new UserControl(), new StubPageController())))
            ]);
        var settings = new SettingsCore();
        // 直达页（无导航项，例如账户页）同样可以恢复，导航高亮保持为空。
        settings.Values["shell.navigation.lastView"] = "account.page";
        var direct = new ShellWindow(registry, new Dialogs(), settings);
        direct.Resources.MergedDictionaries.Add(LoadTheme());
        await direct.InitializeAsync();
        Assert.Null(Get<string?>(direct.DataContext, "CurrentNavigationId"));
        Assert.NotNull(Get<FrameworkElement?>(direct.DataContext, "Content"));
        await direct.DisposeAsync(); direct.Close();

        // 上次页面已不存在（模块被移除）时退回显式默认页。
        settings.Values["shell.navigation.lastView"] = "removed.page";
        var fallback = new ShellWindow(registry, new Dialogs(), settings);
        fallback.Resources.MergedDictionaries.Add(LoadTheme());
        await fallback.InitializeAsync();
        Assert.Equal("tasks.navigation", Get<string?>(fallback.DataContext, "CurrentNavigationId"));
        Assert.NotNull(Get<FrameworkElement?>(fallback.DataContext, "Content"));
        // 失效页面被默认页覆盖落地，下次启动不再重复回退。
        Assert.Equal(("shell", "shell.navigation.lastView", (object?)"tasks.list"), Assert.Single(settings.Preferences));
        Assert.Equal("tasks.list", settings.Values["shell.navigation.lastView"]);
        await fallback.DisposeAsync(); fallback.Close();
    });

    private sealed class InlinePageFactory(Func<ViewPage> create) : IViewFactory
    {
        public ViewPage Create() => create();
    }

    private sealed class StubPageController : IPageController
    {
        internal int Initialized;
        // R2-2：模拟页面存在未保存内容时拒绝离开。
        internal bool Leave = true;
        public Task InitializeAsync() { Initialized++; return Task.CompletedTask; }
        public Task<bool> CanLeaveAsync() => Task.FromResult(Leave);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class GatedPageController(Task gate) : IPageController
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task InitializeAsync() { Started.TrySetResult(); await gate; }
        public Task<bool> CanLeaveAsync() => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public Task Import_preview_lists_tasks_then_merge_creates_one_task() => Sta.Run(async () =>
    {
        var api = new Api();
        var created = new List<CreateTaskRequest>();
        api.Creator = request =>
        {
            created.Add(request);
            return Task.FromResult(OperationResult<TaskItemDto>.Success(new(Guid.NewGuid(), request.Title, request.Notes, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1)));
        };
        var ai = new ImportAi(new AiImportPlan("发布计划", [new("任务一", "备注一"), new("任务二", "备注二")], true));
        var model = new TasksViewModel(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), aiImport: () => ai);
        try
        {
            var count = await model.PrepareImportAsync(@"C:\docs\发布计划.docx");

            Assert.Equal(2, count);
            Assert.True(model.HasImportPreview);
            Assert.True(model.ShowImportModeChoice);
            Assert.Contains("AI 已列出 2 条任务", model.ImportAnalysisNote);
            Assert.Empty(created);

            model.IsImportMerge = true;
            Assert.Equal(TaskImportMode.Merge, model.ImportMode);
            var imported = await model.ConfirmImportAsync();

            Assert.Equal(1, imported);
            Assert.Equal(1, api.Creates);
            var request = Assert.Single(created);
            Assert.Equal("发布计划", request.Title);
            Assert.Contains("任务一", request.Notes);
            Assert.Contains("备注二", request.Notes);
            Assert.False(model.HasImportPreview);
        }
        finally { await model.DisposeAsync(); }
    });

    [Fact]
    public Task Import_preview_splits_multiple_tasks_and_hides_mode_choice_for_single() => Sta.Run(async () =>
    {
        var api = new Api();
        var created = new List<CreateTaskRequest>();
        api.Creator = request =>
        {
            created.Add(request);
            return Task.FromResult(OperationResult<TaskItemDto>.Success(new(Guid.NewGuid(), request.Title, request.Notes, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1)));
        };
        var ai = new ImportAi(new AiImportPlan("计划", [new("任务一", "备注一"), new("任务二", "备注二")], true));
        var model = new TasksViewModel(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), aiImport: () => ai);
        try
        {
            await model.PrepareImportAsync(@"C:\docs\计划.md");
            Assert.True(model.IsImportSplit);
            var imported = await model.ConfirmImportAsync();
            Assert.Equal(2, imported);
            Assert.Equal(["任务一", "任务二"], created.Select(request => request.Title).ToArray());

            var single = new ImportAi(new AiImportPlan("单条", [new("唯一任务", "")], true));
            var singleModel = new TasksViewModel(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(), aiImport: () => single);
            await singleModel.PrepareImportAsync(@"C:\docs\单条.md");
            Assert.True(singleModel.HasImportPreview);
            Assert.False(singleModel.ShowImportModeChoice);
            Assert.Equal(1, await singleModel.ConfirmImportAsync());
            await singleModel.DisposeAsync();
        }
        finally { await model.DisposeAsync(); }
    });

    [Fact]
    public Task Import_preview_falls_back_to_local_parse_and_can_be_cancelled() => Sta.Run(async () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-import-" + Guid.NewGuid().ToString("N") + ".md");
        await File.WriteAllTextAsync(path, "# 标题\n- 第一条\n- 第二条\n");
        try
        {
            var api = new Api();
            var model = new TasksViewModel(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics(),
                aiImport: () => new ImportAi(null, new(ErrorCodes.ValidationFailed, "HTTP 401")));
            try
            {
                var count = await model.PrepareImportAsync(path);
                Assert.True(count >= 1);
                Assert.True(model.HasImportPreview);
                Assert.Contains("本地解析", model.ImportAnalysisNote);
                Assert.Contains("HTTP 401", model.ImportAnalysisNote);
                model.CancelImport();
                Assert.False(model.HasImportPreview);
                Assert.Equal(0, api.Creates);
            }
            finally { await model.DisposeAsync(); }
        }
        finally { File.Delete(path); }
    });

    private sealed class ImportAi(AiImportPlan? plan, OperationError? error = null) : IAiImportApi
    {
        public int Calls { get; private set; }
        public Task<OperationResult<AiImportPlan>> AnalyzeAsync(string path, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(error is { } failure
                ? OperationResult<AiImportPlan>.Failure(failure)
                : OperationResult<AiImportPlan>.Success(plan!));
        }
    }
}
