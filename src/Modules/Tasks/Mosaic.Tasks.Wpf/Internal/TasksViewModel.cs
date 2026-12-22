using System.Collections.ObjectModel;
using System.IO;
using System.Collections.Specialized;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Tasks.Wpf.Internal;

internal sealed class TasksViewModel : ObservableObject, IPageController
{
    private readonly ITasksApi _api;
    private readonly IDisposable? _changeSubscription;
    private bool _changeRefresh,_changePending;
    private readonly IUiDispatcher _dispatcher;
    private readonly IUserDialogService _dialogs;
    private readonly IDiagnosticSink _diagnostics;
    private readonly Mosaic.Settings.Contracts.ISettingsApi? _settings;
    private readonly TaskUiSettingsTarget? _settingsTarget;
    private readonly ITasksConnectionStatus? _connectionStatus;
    private readonly Func<IAiImportApi?>? _aiImport;
    private readonly CancellationTokenSource _lifetime = new();
    private TasksConnectionStatus? _connectionState;
    private bool _connectionSubscribed;
    private bool _connectionBannerVisible;
    private string _connectionBannerTitle = "";
    private string _connectionBannerDetail = "";
    private CancellationTokenSource? _query;
    private long _queryVersion;
    private bool _busy;
    private string _busyFeedback = "";
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _loading;
    private bool _disposed;
    private int _filter;
    private TaskListItemViewModel? _selectedItem;
    private bool _editorOpen;
    private string _listError = "";
    private string _message = "";
    private string _error = "";
    private bool _conflict;
    private TaskItemDto? _archivedVersion;
    private bool _showCharacterCount = true;
    // 任务页内的列表/日历切换只影响本页布局，不进入侧栏导航。
    private bool _calendarView;
    private bool _confirmDelete = true;
    private bool _confirmUnsaved = true;
    private bool _autoSwitchToAllOnHidden = true;
    // 行内完成切换请求进行中的任务；用于防重入，不驱动忙碌遮罩。
    private readonly HashSet<Guid> _pendingCompletion = [];
    // 拖拽改期在途的任务：与完成切换同样走乐观更新，只防重入、不置忙。
    private readonly HashSet<Guid> _pendingPlannedDate = [];
    private bool _defaultFilterApplied;
    private readonly bool _archivedOnly;
    private TaskSortOrder _sortOrder = TaskSortOrder.CreatedDesc;
    private TaskTextSettings _text = TaskTextSettings.Defaults;
    private TasksLayoutSettings _layout = TasksLayoutSettings.Defaults;
    private TasksFeedbackKind _busyKind = TasksFeedbackKind.None;
    private TasksFeedbackKind _listErrorKind = TasksFeedbackKind.None;
    private string? _listErrorApiMessage;
    private string? _listErrorCorrelationId;
    private TasksFeedbackKind _errorKind = TasksFeedbackKind.None;
    private string? _errorApiMessage;
    private string? _errorCorrelationId;
    private TasksFeedbackKind _messageKind = TasksFeedbackKind.None;
    private string? _messageSettingsText;
    private bool _suppressSelectionSync;
    private bool _suppressEditorFeedbackClear;

    internal TasksViewModel(
        ITasksApi api,
        IUiDispatcher dispatcher,
        IUserDialogService dialogs,
        IDiagnosticSink diagnostics,
        Mosaic.Settings.Contracts.ISettingsApi? settings = null,
        TaskUiSettingsTarget? settingsTarget = null, ITaskChangeSource? changes = null, bool archivedOnly = false,
        ITaskAttachmentApi? attachments = null, ITasksConnectionStatus? connectionStatus = null,
        Func<IAiImportApi?>? aiImport = null)
    {
        _archivedOnly = archivedOnly;
        _aiImport = aiImport;
        if (archivedOnly) _filter = 3;
        _api = api;
        _connectionStatus = connectionStatus;
        _changeSubscription=changes?.Subscribe(change=>_ = dispatcher.InvokeAsync(()=>
        {
            if(_disposed)return;_changePending=true;if(_changeRefresh)return;
            _changeRefresh=true; _=RefreshFromChangeAsync();
        }));
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _diagnostics = diagnostics;
        _settings = settings;
        _settingsTarget = settingsTarget;
        Editor = new(attachments, dispatcher);
        Calendar = new(item => _ = SelectFromListAsync(item), date => _ = NewOnDateAsync(date), MoveTaskToDateAsync);
        SelectListViewCommand = new RelayCommand(() => IsCalendarView = false);
        SelectCalendarViewCommand = new RelayCommand(() => IsCalendarView = true);
        LoadCommand = new AsyncRelayCommand(() => LoadAsync(), AsyncRelayCommandOptions.AllowConcurrentExecutions);
        NewCommand = new AsyncRelayCommand(NewAsync, () => !IsBusy && !_archivedOnly);
        SelectCommand = new AsyncRelayCommand<TaskItemDto>(SelectFromCommandAsync, _ => !IsBusy);
        BackToListCommand = new AsyncRelayCommand(BackToListAsync, () => !IsBusy && IsEditorOpen);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy && Editor.IsDirty && !IsArchived);
        ToggleCommand = new AsyncRelayCommand(ToggleAsync, () => !IsBusy && Editor.HasTask && !IsArchived);
        ToggleCompletedCommand = new AsyncRelayCommand<TaskListItemViewModel>(ToggleCompletedFromListAsync, item => !IsBusy && !_archivedOnly && item is not null && !_pendingCompletion.Contains(item.Id));
        ArchiveCommand = new AsyncRelayCommand(ArchiveAsync, () => !IsBusy && Editor.HasTask);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => !IsBusy && Editor.HasTask);
        ReloadCommand = new AsyncRelayCommand(ReloadAsync, () => !IsBusy && Editor.HasTask);
        RetryConnectionCommand = new AsyncRelayCommand(RetryConnectionAsync);
        ArchiveSelectionCommand = new AsyncRelayCommand(ArchiveSelectionAsync, () => !IsBusy && HasMultiSelection);
        DeleteSelectionCommand = new AsyncRelayCommand(DeleteSelectionAsync, () => !IsBusy && HasMultiSelection);
        Editor.PropertyChanged += OnEditorPropertyChanged;
        Items.CollectionChanged += (_, _) => NotifyListState();
        SelectedTasks.CollectionChanged += OnSelectedTasksChanged;
        MosaicLocalizationManager.LanguageChanged += OnLanguageChanged;
        settingsTarget?.Attach(ApplySettings);
    }

    public ObservableCollection<TaskListItemViewModel> Items { get; } = [];
    public ObservableCollection<TaskListItemViewModel> SelectedTasks { get; } = [];
    public TaskEditorViewModel Editor { get; }
    public TaskCalendarViewModel Calendar { get; }
    public IRelayCommand SelectListViewCommand { get; }
    public IRelayCommand SelectCalendarViewCommand { get; }
    public bool IsCalendarView
    {
        get => _calendarView;
        private set
        {
            if (!SetProperty(ref _calendarView, value)) return;
            OnPropertyChanged(nameof(IsListView));
        }
    }
    public bool IsListView => !_calendarView;
    // 多选批量操作占满列表页时不需要视图切换；归档页也没有新建/日历入口。
    public bool ShowViewToggle => !_archivedOnly && !HasMultiSelection;
    public IAsyncRelayCommand LoadCommand { get; }
    public IAsyncRelayCommand NewCommand { get; }
    public IAsyncRelayCommand<TaskItemDto> SelectCommand { get; }
    public IAsyncRelayCommand BackToListCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand ToggleCommand { get; }
    public IAsyncRelayCommand<TaskListItemViewModel> ToggleCompletedCommand { get; }
    public IAsyncRelayCommand ArchiveCommand { get; }
    public bool IsArchived => Editor.Current?.IsArchived == true || (_archivedVersion is { } archived && archived.Id == Editor.Current?.Id);
    public string ArchiveLabel => IsArchived ? TaskLocalization.Localize("Tasks.Unarchive", "恢复任务") : TaskLocalization.Localize("Tasks.Archive", "归档");
    public IAsyncRelayCommand DeleteCommand { get; }
    public IAsyncRelayCommand ReloadCommand { get; }
    public IAsyncRelayCommand RetryConnectionCommand { get; }
    public bool ConnectionBannerVisible
    {
        get => _connectionBannerVisible;
        private set => SetProperty(ref _connectionBannerVisible, value);
    }
    public string ConnectionBannerTitle
    {
        get => _connectionBannerTitle;
        private set => SetProperty(ref _connectionBannerTitle, value);
    }
    public string ConnectionBannerDetail
    {
        get => _connectionBannerDetail;
        private set => SetProperty(ref _connectionBannerDetail, value);
    }
    public string ConnectionRetryLabel => TaskLocalization.Localize("Tasks.Connection.Retry", "重试");
    public IAsyncRelayCommand ArchiveSelectionCommand { get; }
    public IAsyncRelayCommand DeleteSelectionCommand { get; }
    // SelectedTasks 只承载 Ctrl 多选：普通点击单选不会进入该集合，
    // 因此 Count > 0 即多选，不再与单选纠缠。
    public bool HasMultiSelection => SelectedTasks.Count > 0;
    public string SelectionSummary => TaskLocalization.Format("Tasks.Selection.Count", "已选 {0} 项", SelectedTasks.Count);
    public string SelectionArchiveLabel => FilterIndex == 3
        ? TaskLocalization.Format("Tasks.Selection.Restore", "恢复 {0} 项", SelectedTasks.Count)
        : TaskLocalization.Format("Tasks.Selection.Archive", "归档 {0} 项", SelectedTasks.Count);
    public string SelectionDeleteLabel => TaskLocalization.Format("Tasks.Selection.Delete", "删除 {0} 项", SelectedTasks.Count);

    public TaskListItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (ReferenceEquals(_selectedItem, value) || _suppressSelectionSync) return;
            // 无 Ctrl 的点击一律单选：多选期间先清多选，再走正常单选打开详情。
            if (HasMultiSelection) ClearMultiSelection();
            if (value is null)
            {
                SetSelectedItem(null);
                return;
            }
            _ = SelectFromListAsync(value);
        }
    }

    public bool IsEditorOpen
    {
        get => _editorOpen;
        private set
        {
            if (!SetProperty(ref _editorOpen, value)) return;
            OnPropertyChanged(nameof(ShowListMessage));
            BackToListCommand.NotifyCanExecuteChanged();
        }
    }

    public int FilterIndex
    {
        get => _filter;
        set
        {
            if (_archivedOnly && value != 3) return;
            SetFilter(value, load: true);
        }
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (_busy == value) return;
            if (value) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SetProperty(ref _busy, value);
            if (!value) _idle.TrySetResult();
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanRefresh));
            OnPropertyChanged(nameof(BusyFeedback));
            NotifyCommands();
        }
    }

    public string BusyFeedback { get => _busyFeedback; private set => SetProperty(ref _busyFeedback, value); }
    public bool CanEdit => !IsBusy;

    public bool IsLoading
    {
        get => _loading;
        private set
        {
            if (!SetProperty(ref _loading, value)) return;
            NotifyListState();
        }
    }

    public bool IsListEmpty => !IsLoading && !HasListError && Items.Count == 0;
    public bool IsEmpty => IsListEmpty;
    public bool HasListError => !string.IsNullOrEmpty(ListError);
    public bool CanRefresh => !IsLoading && !IsBusy;
    public bool CanRetry => HasListError && CanRefresh;
    public bool HasGeneralError => !string.IsNullOrEmpty(Error) && !HasConflict;
    public bool HasMessage => !string.IsNullOrEmpty(Message);
    public bool ShowCharacterCount => _showCharacterCount;
    public double CompactBreakpoint => _layout.CompactBreakpoint;
    public double EditorPaneWidth { get; private set; } = 480;
    public double PaneGap { get; private set; } = 24;
    public double CompactActionsWidth => _layout.CompactActionsWidth;
    public double CompactActionsHeight => _layout.CompactActionsHeight;
    public double ListMinColumnWidth => _layout.ListMinColumnWidth;
    public double NotesMinHeight => _layout.NotesMinHeight;
    public double TaskButtonMinWidth => _layout.TaskButtonMinWidth;
    public double TaskButtonMinHeight => _layout.TaskButtonMinHeight;
    public bool ShowListMessage => HasMessage && !IsEditorOpen;
    public string CountLabel => FilterIndex switch
    {
        1 => TaskLocalization.Format("Tasks.Count.Open", "{0} 项未完成", Items.Count),
        2 => TaskLocalization.Format("Tasks.Count.Completed", "{0} 项已完成", Items.Count),
        3 => TaskLocalization.Format("Tasks.Count.Archived", "{0} 项已归档", Items.Count),
        _ => Items.Count == 1
            ? TaskLocalization.Localize("Tasks.Count.All.One", "1 项任务")
            : TaskLocalization.Format("Tasks.Count.All", "{0} 项任务", Items.Count)
    };
    public string EmptyTitle => FilterIndex switch { 3 => TaskLocalization.Localize("Tasks.Empty.Archived", "没有归档任务"), 1 => _text.EmptyOpenTitle, 2 => _text.EmptyCompletedTitle, _ => _text.EmptyAllTitle };
    public bool ShowNewTask => !_archivedOnly;
    // 归档页只读：不提供行内完成切换，任务清单与归档页共用同一视图。
    public bool ShowCompletionToggle => !_archivedOnly;
    public bool ShowFilterChooser => !_archivedOnly;
    public string EmptyDescription => FilterIndex switch { 3 => TaskLocalization.Localize("Tasks.Empty.Archived.Description", "归档的任务会显示在这里。"), 1 => _text.EmptyOpenDescription, 2 => _text.EmptyCompletedDescription, _ => _text.EmptyAllDescription };
    public string ListTitle => _archivedOnly || FilterIndex == 3
        ? TaskLocalization.Localize("Tasks.ListTitle.Archived", "已归档任务")
        : TaskLocalization.Localize("Tasks.ListTitle", "任务清单");
    public string ListError
    {
        get => _listError;
        private set
        {
            if (!SetProperty(ref _listError, value)) return;
            NotifyListState();
        }
    }
    public string Message
    {
        get => _message;
        private set
        {
            if (!SetProperty(ref _message, value)) return;
            OnPropertyChanged(nameof(HasMessage));
            OnPropertyChanged(nameof(ShowListMessage));
        }
    }
    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value)) OnPropertyChanged(nameof(HasGeneralError));
        }
    }
    public bool HasConflict
    {
        get => _conflict;
        private set
        {
            if (SetProperty(ref _conflict, value)) OnPropertyChanged(nameof(HasGeneralError));
        }
    }

    public async Task InitializeAsync()
    {
        if (_settings is not null && _settingsTarget?.HasValues != true)
        {
            var values = await _settings.GetValuesAsync(_lifetime.Token);
            if (values.IsSuccess) await _dispatcher.InvokeAsync(() => ApplySettings(values.Value));
        }
        var constraints = await _api.GetConstraintsAsync(_lifetime.Token);
        if (constraints.IsSuccess) await _dispatcher.InvokeAsync(() => Editor.ApplyConstraints(constraints.Value));
        await LoadAsync();
        SubscribeConnectionStatus();
        await RefreshConnectionStatusAsync();
    }

    private async Task LoadAsync(bool silent = false)
    {
        if (_disposed) return;
        var version = ++_queryVersion;
        _query?.Cancel();
        var query = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _query = query;
        ListError = "";
        _listErrorKind = TasksFeedbackKind.None;
        // 后台静默刷新不显示 TaskLoadingOverlay，也不把列表置灰。
        if (!silent) IsLoading = true;
        try
        {
            var archived = FilterIndex == 3;
            // 列表行不需要备注：编辑器与详情通过 GetAsync 取完整数据，列表查询只投影展示字段。
            var result = await _api.ListAsync(new(archived ? TaskFilter.All : (TaskFilter)FilterIndex, _sortOrder)
            { ArchiveScope = archived ? TaskArchiveScope.Archived : TaskArchiveScope.Active, IncludeNotes = false }, query.Token);
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || version != _queryVersion) return;
                // 后台静默刷新失败且列表已有内容时保留现有行，不弹列表错误页。
                if (silent && !result.IsSuccess && Items.Count > 0) return;
                ApplyListResult(result);
            });
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var correlationId = Report(ex);
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || version != _queryVersion) return;
                // 同回包失败：已有行时静默保留，无行时才切换到错误页。
                if (silent && Items.Count > 0) return;
                ClearList();
                SetListError(TasksFeedbackKind.LoadFailed, null, correlationId);
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (version != _queryVersion) return;
                IsLoading = false;
                _query = null;
            });
            query.Dispose();
        }
    }

    private Task NewAsync() => NewOnDateAsync(null);

    private async Task NewOnDateAsync(DateOnly? plannedDate)
    {
        if (_archivedOnly) return;
        if (!await CanLeaveAsync()) return;
        if (FilterIndex != 0) SetFilter(0, load: false);
        LoadEditor(null, plannedDate: plannedDate);
        SetSelectedItem(null);
        IsEditorOpen = true;
        ClearFeedback();
        await LoadAsync();
    }

    private async Task SelectFromCommandAsync(TaskItemDto? task)
    {
        if (task is null) return;
        if (task.Id == Editor.Current?.Id)
        {
            IsEditorOpen = true;
            return;
        }
        var previous = SelectedItem;
        var requested = Items.FirstOrDefault(item => item.Id == task.Id);
        if (requested is not null) SetSelectedItem(requested);
        if (!await SelectAsync(task)) SetSelectedItem(previous);
    }

    private async Task SelectFromListAsync(TaskListItemViewModel requested)
    {
        var previous = SelectedItem;
        SetSelectedItem(requested);
        if (requested.Id == Editor.Current?.Id)
        {
            IsEditorOpen = true;
            return;
        }
        // 打开详情成功时不以接口回包重建选中引用：回包是新 DTO 实例，按 Id 回查 Items
        // 若列表内容与回包不一致（测试替身 GetAsync 与 Query 各回一份）会把选中清成 null；
        // 单选锚点就是列表中被点击的那个实例。
        var ok = await SelectAsync(requested.Item);
        if (!ok) SetSelectedItem(previous);
        else if (!ReferenceEquals(SelectedItem, requested)) SetSelectedItem(requested);
    }

    // Ctrl 多选：切换整项选中状态（已选则减选、未选则加选），不打开任务详情
    // （详情区改由多选操作面板占用）。返回 true 表示已按多选处理。
    public bool ToggleSelection(TaskListItemViewModel? item)
    {
        if (item is null || IsBusy) return HasMultiSelection;
        var index = SelectedTasks.IndexOf(item);
        if (index >= 0)
        {
            SelectedTasks.RemoveAt(index);
            return true;
        }
        if (!HasMultiSelection)
        {
            if (IsBusy || _disposed) return false;
            EnterBusy(TasksFeedbackKind.Loading);
            try
            {
                // 首项加选时清空编辑会话进入多选；_suppressSelectionSync 防止属性通知
                // 途中被外部对 SelectedItem 赋值打断（清空通知先于 Add 发出，
                // 处理方看到的多选状态仍是 false）。
                _suppressSelectionSync = true;
                SetSelectedItem(null);
                LoadEditor(null);
                _archivedVersion = null;
                IsEditorOpen = false;
                ClearFeedback();
            }
            finally
            {
                ExitBusy();
                _suppressSelectionSync = false;
            }
        }
        SelectedTasks.Add(item);
        return true;
    }

    private async Task ArchiveSelectionAsync() => await ArchiveTargetsAsync(SelectedTasks.ToArray());

    private async Task ArchiveTargetsAsync(TaskListItemViewModel[] targets)
    {
        if (targets.Length == 0) return;
        var restoring = FilterIndex == 3;
        EnterBusy(TasksFeedbackKind.Updating);
        ClearFeedback();
        var succeeded = 0;
        OperationError? failure = null;
        // 记录真正失败的项（可能夹在成功项中间），刷新后只保留这些项仍处于选中状态。
        var failed = new List<TaskListItemViewModel>();
        try
        {
            foreach (var target in targets)
            {
                var result = await _api.SetArchivedAsync(new(target.Id, !restoring, target.Item.Revision), _lifetime.Token);
                if (result.IsSuccess) succeeded++;
                else
                {
                    failed.Add(target);
                    failure ??= result.Error;
                }
            }
            if (failure is not null)
            {
                if (succeeded > 0)
                    ShowMessage(TaskLocalization.Format("Tasks.Selection.Archive.Partial", "已处理 {0}/{1} 项，其余失败：{2}", succeeded, targets.Length, failure.Message));
                else
                    ShowError(failure);
            }
            else
            {
                ShowMessage(restoring
                    ? TaskLocalization.Format("Tasks.Selection.Restored", "已恢复 {0} 项任务。", succeeded)
                    : TaskLocalization.Format("Tasks.Selection.Archived", "已归档 {0} 项任务。", succeeded));
            }
            // 先按归档结果把已移出列表的项移出多选集合，再刷新列表：当前筛选下已归档
            // 的项不会出现在刷新后的列表里，仅靠 ApplyListResult 的按 Id 裁剪无法识别。
            if (succeeded > 0)
            {
                for (var index = SelectedTasks.Count - 1; index >= 0; index--)
                {
                    if (!failed.Any(item => ReferenceEquals(item, SelectedTasks[index])))
                        SelectedTasks.RemoveAt(index);
                }
            }
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { SetError(TasksFeedbackKind.ToggleFailed, null, Report(ex)); }
        finally { ExitBusy(); }
    }

    private async Task DeleteSelectionAsync() => await DeleteTargetsAsync(SelectedTasks.ToArray());

    private async Task DeleteTargetsAsync(TaskListItemViewModel[] targets)
    {
        if (targets.Length == 0) return;
        if ((_confirmDelete || FilterIndex == 3) && !await _dialogs.ConfirmDeleteAsync(
                TaskLocalization.Format("Tasks.Selection.Delete.Confirm", "{0} 项任务", targets.Length))) return;
        EnterBusy(TasksFeedbackKind.Deleting);
        ClearFeedback();
        var succeeded = 0;
        OperationError? failure = null;
        var failed = new List<TaskListItemViewModel>();
        try
        {
            foreach (var target in targets)
            {
                var result = await _api.DeleteAsync(new(target.Id, target.Item.Revision), _lifetime.Token);
                if (result.IsSuccess) succeeded++;
                else
                {
                    failed.Add(target);
                    failure ??= result.Error;
                }
            }
            if (failure is not null)
            {
                if (succeeded > 0)
                    ShowMessage(TaskLocalization.Format("Tasks.Selection.Delete.Partial", "已删除 {0}/{1} 项，其余失败：{2}", succeeded, targets.Length, failure.Message));
                else
                    ShowError(failure);
            }
            else
            {
                ShowMessage(TaskLocalization.Format("Tasks.Selection.Deleted", "已删除 {0} 项任务。", succeeded));
            }
            // 先按删除结果把已删除项移出多选集合，再刷新列表：测试替身的删除是无状态的，
            // 刷新后的列表仍含已删项，仅靠 ApplyListResult 的按 Id 裁剪无法识别删除。
            if (succeeded > 0)
            {
                for (var index = SelectedTasks.Count - 1; index >= 0; index--)
                {
                    if (!failed.Any(item => ReferenceEquals(item, SelectedTasks[index])))
                        SelectedTasks.RemoveAt(index);
                }
            }
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { SetError(TasksFeedbackKind.DeleteFailed, null, Report(ex)); }
        finally { ExitBusy(); }
    }

    /// <summary>右键菜单定位任务：已多选时保留多选，否则切到该任务为单选（不打开编辑器）。</summary>
    public void SelectForContextMenu(TaskListItemViewModel item)
    {
        if (HasMultiSelection)
        {
            if (SelectedTasks.Any(selected => ReferenceEquals(selected, item))) return;
            ClearMultiSelection();
        }
        SetSelectedItem(item);
    }

    public bool HasArchivedFilter => FilterIndex == 3;

    public async Task EditFromContextAsync(TaskListItemViewModel? item)
    {
        if (IsBusy || item is null) return;
        await SelectFromCommandAsync(item.Item);
    }

    public async Task ToggleFromContextAsync(TaskListItemViewModel? item)
    {
        if (IsBusy || item is null) return;
        await ToggleCompletedFromListAsync(item);
    }

    public async Task ArchiveFromContextAsync(TaskListItemViewModel? item)
    {
        if (IsBusy) return;
        if (HasMultiSelection) { await ArchiveSelectionAsync(); return; }
        if (item is not null) await ArchiveTargetsAsync([item]);
    }

    public async Task DeleteFromContextAsync(TaskListItemViewModel? item)
    {
        if (IsBusy) return;
        if (HasMultiSelection) { await DeleteSelectionAsync(); return; }
        if (item is not null) await DeleteTargetsAsync([item]);
    }

    private async Task<bool> SelectAsync(TaskItemDto task)
    {
        // 未保存确认不是点击保护，保留；其余不置忙，点选只读本地副本。
        if (!await CanLeaveAsync()) return false;
        try
        {
            // 点选任务只读本地副本；实时同步由 stream 推送驱动，打开编辑器前不再触发同步拉取。
            var result = await _api.GetAsync(task.Id, _lifetime.Token);
            if (result.IsSuccess)
            {
                LoadEditor(result.Value);
                SetSelectedItem(Items.FirstOrDefault(item => item.Id == result.Value.Id));
                IsEditorOpen = true;
                ClearFeedback();
                return true;
            }
            ShowError(result.Error!);
            await LoadAsync();
            return false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Message = "";
            _messageKind = TasksFeedbackKind.None;
            HasConflict = false;
            SetError(TasksFeedbackKind.OpenFailed, null, Report(ex));
            return false;
        }
    }

    // 旧导入路径：按指定模式直接把文档草稿逐条走 CreateAsync 落库，保留给批量/无 UI 调用；界面走 PrepareImportAsync → ConfirmImportAsync。
    public async Task<int> ImportFilesAsync(IReadOnlyList<string> paths, TaskImportMode mode)
    {
        if (IsBusy || _disposed || _archivedOnly || paths.Count == 0) return 0;
        ClearFeedback();
        EnterBusy(TasksFeedbackKind.Saving);
        var imported = 0;
        var skipped = 0;
        try
        {
            foreach (var path in paths)
            {
                TaskImportDocument document;
                try { document = TaskDocumentImport.Read(path, mode); }
                catch (Exception ex) { skipped++; Report(ex); continue; }
                foreach (var draft in document.Drafts)
                {
                    var title = draft.Title.Trim();
                    if (title.Length == 0) { skipped++; continue; }
                    var created = await _api.CreateAsync(new(title, draft.Notes.Trim()), _lifetime.Token);
                    if (created.IsSuccess) imported++; else skipped++;
                }
            }
            await LoadAsync();
            if (imported > 0 && skipped == 0)
                ShowMessage(TaskLocalization.Format("Tasks.Import.Success", "已导入 {0} 条任务", imported));
            else if (imported > 0)
                ShowMessage(TaskLocalization.Format("Tasks.Import.Partial", "已导入 {0} 条任务，{1} 条未导入", imported, skipped));
            else ShowMessage(TaskLocalization.Localize("Tasks.Import.None", "没有可导入的任务"));
            return imported;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return imported; }
        catch (Exception ex) { SetError(TasksFeedbackKind.SaveFailed, null, Report(ex)); return imported; }
        finally { ExitBusy(); }
    }

    private IReadOnlyList<TaskImportDraft> _importPreview = [];
    private string _importSourceName = string.Empty;
    private TaskImportMode _importMode = TaskImportMode.Split;
    private string _importAnalysisNote = string.Empty;

    public IReadOnlyList<TaskImportDraft> ImportPreview => _importPreview;
    public bool HasImportPreview => _importPreview.Count > 0;
    public bool ShowImportModeChoice => _importPreview.Count > 1;
    public string ImportSourceName => _importSourceName;
    public string ImportAnalysisNote => _importAnalysisNote;

    public TaskImportMode ImportMode
    {
        get => _importMode;
        set
        {
            if (!SetProperty(ref _importMode, value)) return;
            OnPropertyChanged(nameof(IsImportSplit));
            OnPropertyChanged(nameof(IsImportMerge));
        }
    }

    public bool IsImportSplit { get => _importMode == TaskImportMode.Split; set { if (value) ImportMode = TaskImportMode.Split; } }
    public bool IsImportMerge { get => _importMode == TaskImportMode.Merge; set { if (value) ImportMode = TaskImportMode.Merge; } }

    // 导入第一步：只选文件，由 AI 列出任务；未配置 AI 或 AI 失败时改用本地解析列出。列出来后由用户决定拆分或合并。
    public async Task<int> PrepareImportAsync(string path)
    {
        if (IsBusy || _disposed || _archivedOnly || string.IsNullOrWhiteSpace(path)) return 0;
        ClearFeedback();
        EnterBusy(TasksFeedbackKind.Saving);
        try
        {
            AiImportPlan? plan = null;
            var failure = string.Empty;
            var ai = _aiImport?.Invoke();
            if (ai is not null)
            {
                try
                {
                    var result = await ai.AnalyzeAsync(path, _lifetime.Token);
                    if (result.IsSuccess) plan = result.Value;
                    else failure = result.Error?.Message ?? string.Empty;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return 0; }
                catch (Exception ex) { failure = ex.Message; Report(ex); }
            }
            if (plan is null)
            {
                TaskImportDocument document;
                try { document = TaskDocumentImport.Read(path, TaskImportMode.Split); }
                catch (Exception ex) { SetError(TasksFeedbackKind.SaveFailed, null, Report(ex)); return 0; }
                plan = new AiImportPlan(Path.GetFileNameWithoutExtension(path),
                    document.Drafts.Select(draft => new AiImportTask(draft.Title, draft.Notes)).ToArray(), false);
            }
            var drafts = plan.Tasks
                .Select(task => new TaskImportDraft(task.Title.Trim(), task.Notes.Trim()))
                .Where(draft => draft.Title.Length > 0)
                .ToArray();
            if (drafts.Length == 0)
            {
                ClearImportPreview();
                ShowMessage(TaskLocalization.Localize("Tasks.Import.None", "没有可导入的任务"));
                return 0;
            }
            _importSourceName = string.IsNullOrWhiteSpace(plan.SourceName) ? Path.GetFileNameWithoutExtension(path) : plan.SourceName;
            _importPreview = drafts;
            _importMode = TaskImportMode.Split;
            _importAnalysisNote = failure.Length > 0
                ? TaskLocalization.Format("Tasks.Import.AiFallback", "AI 分析失败（{0}），已改用本地解析列出 {1} 条任务", failure, drafts.Length)
                : plan.AnalyzedByAi
                    ? TaskLocalization.Format("Tasks.Import.AiListed", "AI 已列出 {0} 条任务", drafts.Length)
                    : TaskLocalization.Format("Tasks.Import.LocalListed", "本地解析列出 {0} 条任务（未配置 AI API）", drafts.Length);
            RaiseImportChanged();
            return drafts.Length;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return 0; }
        catch (Exception ex) { SetError(TasksFeedbackKind.SaveFailed, null, Report(ex)); return 0; }
        finally { ExitBusy(); }
    }

    // 导入第二步：按用户选择的拆分/合并把预览列表落库（与新建同一条 CreateAsync 路径，含同步外发）。
    public async Task<int> ConfirmImportAsync()
    {
        if (IsBusy || _disposed || _archivedOnly || _importPreview.Count == 0) return 0;
        var merged = _importPreview.Count > 1 && _importMode == TaskImportMode.Merge;
        var drafts = merged
            ? new TaskImportDraft[]
            {
                new(_importSourceName.Length > 0 ? _importSourceName : TaskLocalization.Localize("Tasks.Import.MergedTitle", "导入的任务"),
                    BuildMergedNotes(_importPreview))
            }
            : _importPreview.ToArray();
        ClearImportPreview();
        ClearFeedback();
        EnterBusy(TasksFeedbackKind.Saving);
        var imported = 0;
        var skipped = 0;
        try
        {
            foreach (var draft in drafts)
            {
                var title = draft.Title.Trim();
                if (title.Length == 0) { skipped++; continue; }
                var created = await _api.CreateAsync(new(title, draft.Notes.Trim()), _lifetime.Token);
                if (created.IsSuccess) imported++; else skipped++;
            }
            await LoadAsync();
            if (imported > 0 && skipped == 0)
                ShowMessage(TaskLocalization.Format("Tasks.Import.Success", "已导入 {0} 条任务", imported));
            else if (imported > 0)
                ShowMessage(TaskLocalization.Format("Tasks.Import.Partial", "已导入 {0} 条任务，{1} 条未导入", imported, skipped));
            else ShowMessage(TaskLocalization.Localize("Tasks.Import.None", "没有可导入的任务"));
            return imported;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return imported; }
        catch (Exception ex) { SetError(TasksFeedbackKind.SaveFailed, null, Report(ex)); return imported; }
        finally { ExitBusy(); }
    }

    public void CancelImport()
    {
        if (_importPreview.Count == 0) return;
        ClearImportPreview();
    }

    private static string BuildMergedNotes(IReadOnlyList<TaskImportDraft> drafts) =>
        string.Join("\n\n", drafts.Select(draft => draft.Notes.Length > 0 ? "## " + draft.Title + "\n" + draft.Notes : "## " + draft.Title));

    private void ClearImportPreview()
    {
        _importPreview = [];
        _importSourceName = string.Empty;
        _importAnalysisNote = string.Empty;
        RaiseImportChanged();
    }

    private void RaiseImportChanged()
    {
        OnPropertyChanged(nameof(ImportPreview));
        OnPropertyChanged(nameof(HasImportPreview));
        OnPropertyChanged(nameof(ShowImportModeChoice));
        OnPropertyChanged(nameof(ImportSourceName));
        OnPropertyChanged(nameof(ImportAnalysisNote));
        OnPropertyChanged(nameof(ImportMode));
        OnPropertyChanged(nameof(IsImportSplit));
        OnPropertyChanged(nameof(IsImportMerge));
    }

    private async Task<bool> SaveAsync()
    {
        if (IsBusy || _disposed || IsArchived) return false;
        if (!Editor.IsDirty) return true;
        ClearFeedback();
        if (!Editor.Validate()) return false;
        EnterBusy(TasksFeedbackKind.Saving);
        try
        {
            var saved = await SaveContentAsync(Editor.Current);
            if (saved is null) return false;
            LoadEditor(saved, preservePendingAttachments: true);
            // 附件落库失败不回滚任务本体，但必须返回 false：CanLeaveAsync 的保存分支
            // 因此不离开窗口，失败附件留在暂存清单里并在 Message 显示明细。
            var attachmentFailure = await Editor.FlushPendingAttachmentsAsync(saved, _lifetime.Token);
            EnsureTaskVisible(saved);
            if (attachmentFailure is not null)
            {
                ShowMessage(attachmentFailure);
                await LoadAsync();
                return false;
            }
            ShowMessage(_text.SaveSuccess);
            await LoadAsync();
            // 编辑已内嵌在任务页里：保存后保持编辑会话与行选中不变，继续查看/内联修改。
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError(TasksFeedbackKind.SaveFailed, null, Report(ex));
            return false;
        }
        finally
        {
            ExitBusy();
        }
    }

    // 新建走 CreateTaskRequest 一次写入（含预填日期）；编辑先提交内容，再按需单独提交日期。
    // 日期另走 SetPlannedDateAsync 的原因：内容未变时不该推进 Revision，且日期接口负责冲突判定。
    // 任一步失败返回 null 并保留弹窗，日期步骤失败先用已成功的内容结果回填基线。
    private async Task<TaskItemDto?> SaveContentAsync(TaskItemDto? current)
    {
        if (current is null)
        {
            var created = await _api.CreateAsync(new(Editor.Title, Editor.Notes) { PlannedDateUtc = Editor.PlannedDate }, _lifetime.Token);
            if (created.IsSuccess) return created.Value;
            if (!Editor.SetFieldError(created.Error!)) ShowError(created.Error!);
            if (created.Error!.Code == ErrorCodes.Conflict) await LoadAsync(silent: true);
            return null;
        }

        var saved = current;
        var contentDirty = Editor.Title != current.Title
            || Editor.Notes != current.Notes
            || Editor.PendingAttachments.Count > 0;
        if (contentDirty)
        {
            var updated = await _api.UpdateAsync(new(current.Id, Editor.Title, Editor.Notes, current.Revision), _lifetime.Token);
            if (!updated.IsSuccess)
            {
                if (!Editor.SetFieldError(updated.Error!)) ShowError(updated.Error!);
                if (updated.Error!.Code == ErrorCodes.Conflict) await LoadAsync(silent: true);
                return null;
            }
            saved = updated.Value;
        }

        if (Editor.PlannedDate != saved.PlannedDateUtc)
        {
            var dated = await _api.SetPlannedDateAsync(saved.Id, Editor.PlannedDate, saved.Revision, _lifetime.Token);
            if (!dated.IsSuccess)
            {
                // 内容可能已落库：先回填到该结果，避免用户重试时把内容再提交一次或丢失。
                LoadEditor(saved, preservePendingAttachments: true);
                if (!Editor.SetFieldError(dated.Error!)) ShowError(dated.Error!);
                if (dated.Error!.Code == ErrorCodes.Conflict) await LoadAsync(silent: true);
                return null;
            }
            saved = dated.Value;
        }
        return saved;
    }

    private async Task ToggleAsync()
    {
        // 完成切换从弹窗发出；若 CanLeaveAsync 的未保存守卫先触发保存，SaveAsync 会
        // 关闭编辑会话。这里记录进入时的状态，切换成功后在弹窗里继续停留。
        var keepEditorOpen = IsEditorOpen;
        if (!await CanLeaveAsync() || Editor.Current is not { } current) return;
        EnterBusy(TasksFeedbackKind.Updating);
        ClearFeedback();
        try
        {
            var result = await _api.SetCompletedAsync(new(current.Id, !current.IsCompleted, current.Revision), _lifetime.Token);
            if (result.IsSuccess)
            {
                // 本地更新列表行，不再整表刷新，避免遮罩闪屏。
                var row = Items.FirstOrDefault(entry => entry.Id == result.Value.Id);
                var switched = row is not null && ApplyCompletionVisibility(row, result.Value);
                if (row is null) EnsureTaskVisible(result.Value);
                if (switched) await LoadAsync(silent: true);
                LoadEditor(result.Value);
                if (keepEditorOpen) IsEditorOpen = true;
                ShowMessage(result.Value.IsCompleted ? _text.CompletedSuccess : _text.RestoredSuccess);
            }
            else
            {
                ShowError(result.Error!);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetError(TasksFeedbackKind.ToggleFailed, null, Report(ex));
        }
        finally
        {
            Calendar.Refresh(Items);
            ExitBusy();
        }
    }
    // 任务清单行内完成切换：直接提交该行的 SetCompletedAsync（携带行 Revision），
    // 不经过选中/详情流程。点击即翻转、不进入忙碌态；成功以回包校准行并本地处理可见性，
    // 失败回滚；Revision 冲突时静默重取对账。
    private async Task ToggleCompletedFromListAsync(TaskListItemViewModel? item)
    {
        if (item is null || IsBusy || _archivedOnly || !_pendingCompletion.Add(item.Id)) return;
        var previous = item.Item;
        var target = !previous.IsCompleted;
        ClearFeedback();
        item.Update(previous with { IsCompleted = target }, _text.UntitledTask);
        NotifyCommands();
        try
        {
            var result = await _api.SetCompletedAsync(new(previous.Id, target, previous.Revision), _lifetime.Token);
            if (result.IsSuccess)
            {
                item.Update(result.Value, _text.UntitledTask);
                // 编辑器正显示同一任务时同步回包，避免随后保存带上旧 Revision。
                RebaseEditor(result.Value);
                if (ApplyCompletionVisibility(item, result.Value))
                    await LoadAsync(silent: true);
                ShowMessage(result.Value.IsCompleted ? _text.CompletedSuccess : _text.RestoredSuccess);
            }
            else
            {
                item.Update(previous, _text.UntitledTask);
                ShowError(result.Error!);
                if (result.Error!.Code == ErrorCodes.Conflict)
                    await LoadAsync(silent: true);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            item.Update(previous, _text.UntitledTask);
        }
        catch (Exception ex)
        {
            item.Update(previous, _text.UntitledTask);
            SetError(TasksFeedbackKind.ToggleFailed, null, Report(ex));
        }
        finally
        {
            _pendingCompletion.Remove(item.Id);
            // 行内完成切换可能改变了当前筛选/日历归属，两种视图都按最新行快照重建。
            Calendar.Refresh(Items);
            NotifyCommands();
        }
    }
    // 日历拖放改期：放置端只给任务 Id，这里按当前列表回查行再提交改期。
    internal async Task<bool> MoveTaskToDateAsync(Guid taskId, DateOnly? date)
    {
        var item = Items.FirstOrDefault(entry => entry.Id == taskId);
        return item is not null && await MoveTaskToDateAsync(item, date);
    }

    // 拖拽改期与行内完成切换共用乐观策略：先改行与日历，接口失败再回滚；
    // 不置 IsBusy，避免整页遮罩闪屏。目标日期与原日期相同为 no-op。
    internal async Task<bool> MoveTaskToDateAsync(TaskListItemViewModel item, DateOnly? date)
    {
        if (item is null || _archivedOnly) return false;
        if (date == item.Item.PlannedDateUtc) return true;
        if (!_pendingPlannedDate.Add(item.Id)) return false;
        var previous = item.Item;
        ClearFeedback();
        item.Update(previous with { PlannedDateUtc = date }, _text.UntitledTask);
        Calendar.Refresh(Items);
        NotifyCommands();
        try
        {
            var result = await _api.SetPlannedDateAsync(previous.Id, date, previous.Revision, _lifetime.Token);
            if (result.IsSuccess)
            {
                item.Update(result.Value, _text.UntitledTask);
                // 编辑器正显示同一任务时同步回包，避免随后保存带上旧 Revision。
                RebaseEditor(result.Value);
                return true;
            }
            item.Update(previous, _text.UntitledTask);
            ShowError(result.Error!);
            if (result.Error!.Code == ErrorCodes.Conflict)
                await LoadAsync(silent: true);
            return false;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            item.Update(previous, _text.UntitledTask);
            return false;
        }
        catch (Exception ex)
        {
            item.Update(previous, _text.UntitledTask);
            SetError(TasksFeedbackKind.DateMoveFailed, null, Report(ex));
            return false;
        }
        finally
        {
            _pendingPlannedDate.Remove(item.Id);
            Calendar.Refresh(Items);
            NotifyCommands();
        }
    }

    // 完成切换后该行是否仍属于当前筛选；不满足时按设置切换筛选或直接从列表移除。
    // 返回 true 表示已切到「全部」筛选，调用方需静默重取以补齐该筛选的完整列表。
    private bool ApplyCompletionVisibility(TaskListItemViewModel item, TaskItemDto task)
    {
        if (IsVisibleInCurrentFilter(task)) return false;
        if (_autoSwitchToAllOnHidden)
        {
            SetFilter(0, load: false);
            return true;
        }
        Items.Remove(item);
        PruneMultiSelection();
        SetSelectedItem(null);
        NotifyListState();
        return false;
    }

    private TaskItemDto? CurrentArchiveVersion => _archivedVersion is { } archived && archived.Id == Editor.Current?.Id
        ? archived : Editor.Current;

    private async Task ArchiveAsync()
    {
        if (CurrentArchiveVersion is not { } current) return;
        if (!current.IsArchived && Editor.IsDirty)
        {
            var choice = await _dialogs.AskUnsavedChangesAsync();
            if (choice == UnsavedChoice.Cancel || (choice == UnsavedChoice.Save && !await SaveAsync())) return;
            current = CurrentArchiveVersion ?? current;
            if (current.IsArchived) return;
        }
        EnterBusy(TasksFeedbackKind.Updating);
        ClearFeedback();
        try
        {
            var result = await _api.SetArchivedAsync(new(current.Id, !current.IsArchived, current.Revision), _lifetime.Token);
            if (!result.IsSuccess) { ShowError(result.Error!); return; }
            _archivedVersion = null;
            if (current.IsArchived && Editor.IsDirty && Editor.Current is { } baseline)
            {
                var title = Editor.Title;
                var notes = Editor.Notes;
                SetFilter(0, load: false);
                if (baseline.Title == result.Value.Title && baseline.Notes == result.Value.Notes)
                {
                    LoadEditor(result.Value);
                    Editor.Title = title;
                    Editor.Notes = notes;
                }
                else
                {
                    ShowError(new(ErrorCodes.Conflict, "任务内容已更改。请先复制草稿，再重新加载。", MessageKey: "Tasks.Error.Conflict"));
                }
            }
            else
            {
                LoadEditor(null);
                SetSelectedItem(null);
                IsEditorOpen = false;
            }
            ShowMessage(result.Value.IsArchived
                ? TaskLocalization.Localize("Tasks.Archive.Success", "任务已归档。")
                : TaskLocalization.Localize("Tasks.Unarchive.Success", "任务已恢复到活跃列表。"));
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { SetError(TasksFeedbackKind.ToggleFailed, null, Report(ex)); }
        finally { ExitBusy(); }
    }

    private async Task DeleteAsync()
    {
        if (CurrentArchiveVersion is not { } current || ((_confirmDelete || current.IsArchived) && !await _dialogs.ConfirmDeleteAsync(current.Title))) return;
        EnterBusy(TasksFeedbackKind.Deleting);
        ClearFeedback();
        try
        {
            var result = await _api.DeleteAsync(new(current.Id, current.Revision), _lifetime.Token);
            if (result.IsSuccess)
            {
                LoadEditor(null);
                SetSelectedItem(null);
                IsEditorOpen = false;
                ShowMessage(_text.DeleteSuccess);
                await LoadAsync();
            }
            else
            {
                ShowError(result.Error!);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetError(TasksFeedbackKind.DeleteFailed, null, Report(ex));
        }
        finally
        {
            ExitBusy();
        }
    }

    private async Task ReloadAsync()
    {
        if (Editor.Current is not { } current) return;
        // 与 ToggleAsync 相同：重载前若守卫选择保存，保存会关闭弹窗；重载成功后恢复编辑会话。
        var keepEditorOpen = IsEditorOpen;
        if (Editor.IsDirty)
        {
            if (!_confirmUnsaved)
            {
                LoadEditor(Editor.Current);
            }
            else
            {
            var choice = await _dialogs.AskUnsavedChangesAsync();
            if (choice == UnsavedChoice.Cancel || (choice == UnsavedChoice.Save && !await SaveAsync())) return;
            }
        }
        EnterBusy(TasksFeedbackKind.Reloading);
        ClearFeedback();
        try
        {
            var result = await _api.GetAsync(current.Id, _lifetime.Token);
            if (result.IsSuccess)
            {
                LoadEditor(result.Value);
                if (keepEditorOpen) IsEditorOpen = true;
                ShowReloadedMessage();
            }
            else if (result.Error!.Code == ErrorCodes.NotFound)
            {
                LoadEditor(null);
                IsEditorOpen = false;
                ShowError(result.Error);
            }
            else
            {
                ShowError(result.Error!);
            }
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetError(TasksFeedbackKind.ReloadFailed, null, Report(ex));
        }
        finally
        {
            ExitBusy();
        }
    }

    private async Task BackToListAsync()
    {
        if (IsBusy) await _idle.Task;
        if (Editor.IsDirty)
        {
            if (!_confirmUnsaved)
            {
                LoadEditor(Editor.Current);
                SetSelectedItem(null);
                IsEditorOpen = false;
                return;
            }
            switch (await _dialogs.AskUnsavedChangesAsync())
            {
                case UnsavedChoice.Cancel:
                    return;
                case UnsavedChoice.Save when !await SaveAsync():
                    return;
                case UnsavedChoice.Discard:
                    LoadEditor(Editor.Current);
                    break;
            }
        }
        SetSelectedItem(null);
        IsEditorOpen = false;
    }

    public async Task<bool> CanLeaveAsync()
    {
        if (IsBusy) await _idle.Task;
        if (!Editor.IsDirty || !_confirmUnsaved) return true;
        return await _dialogs.AskUnsavedChangesAsync() switch
        {
            // 放弃：把编辑器重置回已保存内容，草稿里的待添加附件一并丢弃后再离开。
            UnsavedChoice.Discard => DiscardEditorChanges(),
            UnsavedChoice.Save => await SaveAsync(),
            _ => false
        };
    }

    private bool DiscardEditorChanges()
    {
        LoadEditor(Editor.Current);
        return true;
    }

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskEditorViewModel.HasTask))
        {
            if (!Editor.HasTask && _archivedOnly && _archivedVersion is null) IsEditorOpen = false;
        }
        NotifyCommands();
        // N63：TaskEditorViewModel.Load 会无条件重发 Title/Notes/PlannedDate 通知，后台同步变
        // 更在保存/切换提示出现后会再次重载当前记录。程序化重载后 IsDirty 为 false（基线已随
        // 记录切换），不能清掉列表或弹窗上的操作反馈；用户在弹窗里改字段才会让 IsDirty 变 true，
        // 此时仍立即清除旧反馈。
        if (!_suppressEditorFeedbackClear
            && Editor.IsDirty
            && e.PropertyName is nameof(TaskEditorViewModel.Title) or nameof(TaskEditorViewModel.Notes) or nameof(TaskEditorViewModel.PlannedDate))
            ClearFeedback();
    }

    // 同一任务被本进程其他入口（日历改期、行内完成切换）推进后同步编辑器基线：
    // 无未保存修改直接重载；有则只推进 Revision 与未被编辑的日期，保留用户输入，避免保存撞旧 Revision。
    private void RebaseEditor(TaskItemDto task)
    {
        if (Editor.Current is not { } current || current.Id != task.Id) return;
        if (!Editor.IsDirty)
        {
            LoadEditor(task);
            return;
        }
        _suppressEditorFeedbackClear = true;
        try { Editor.Rebase(task); }
        finally { _suppressEditorFeedbackClear = false; }
    }

    // 所有由视图模型发起的编辑会话重载都走这里：Load 内部会重发字段通知，
    // 期间必须屏蔽「改字段清反馈」逻辑，否则会误清刚显示的保存/切换提示。
    private void LoadEditor(TaskItemDto? task, bool preservePendingAttachments = false, DateOnly? plannedDate = null)
    {
        _suppressEditorFeedbackClear = true;
        try { Editor.Load(task, preservePendingAttachments, plannedDate); }
        finally { _suppressEditorFeedbackClear = false; }
    }

    private void SetFilter(int value, bool load)
    {
        if (value is not (>= 0 and <= 3) || !SetProperty(ref _filter, value, nameof(FilterIndex))) return;
        ClearMultiSelection();
        if (!Editor.IsDirty)
        {
            LoadEditor(null);
            SetSelectedItem(null);
            IsEditorOpen = false;
            ClearFeedback();
        }
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        OnPropertyChanged(nameof(ListTitle));
        if (load) LoadCommand.Execute(null);
    }

    private bool IsVisibleInCurrentFilter(TaskItemDto task) => FilterIndex switch
    {
        1 => !task.IsCompleted,
        2 => task.IsCompleted,
        _ => true
    };

    private void EnsureTaskVisible(TaskItemDto task)
    {
        if (IsVisibleInCurrentFilter(task) || !_autoSwitchToAllOnHidden) return;
        SetFilter(0, load: false);
    }

    private void EnterBusy(TasksFeedbackKind kind)
    {
        _busyKind = kind;
        BusyFeedback = RenderBusy(kind);
        IsBusy = true;
    }

    private void ExitBusy()
    {
        IsBusy = false;
        _busyKind = TasksFeedbackKind.None;
        BusyFeedback = "";
    }

    private void ClearFeedback()
    {
        Error = "";
        Message = "";
        _errorKind = TasksFeedbackKind.None;
        _messageKind = TasksFeedbackKind.None;
        HasConflict = false;
    }

    private void ShowMessage(string message)
    {
        Error = "";
        _errorKind = TasksFeedbackKind.None;
        HasConflict = false;
        _messageKind = TasksFeedbackKind.SettingsText;
        _messageSettingsText = message;
        Message = message;
    }

    private void ShowReloadedMessage()
    {
        Error = "";
        _errorKind = TasksFeedbackKind.None;
        HasConflict = false;
        _messageKind = TasksFeedbackKind.Reloaded;
        _messageSettingsText = null;
        Message = TaskLocalization.Localize("Tasks.Message.Reloaded", "已重新加载");
    }

    private void SetListError(TasksFeedbackKind kind, string? apiMessage, string? correlationId)
    {
        _listErrorKind = kind;
        _listErrorApiMessage = apiMessage;
        _listErrorCorrelationId = correlationId;
        ListError = RenderError(kind, apiMessage, correlationId);
    }

    private void SetError(TasksFeedbackKind kind, string? apiMessage, string? correlationId)
    {
        _errorKind = kind;
        _errorApiMessage = apiMessage;
        _errorCorrelationId = correlationId;
        Error = RenderError(kind, apiMessage, correlationId);
    }

    private void ApplyListResult(OperationResult<IReadOnlyList<TaskItemDto>> result)
    {
        if (result.IsSuccess)
        {
            // N59：编辑会话关闭（保存后弹窗已收尾）时不再按 Editor.Current 恢复行选中；
            // 否则后台刷新会把刚清掉的选中重新写回，列表高亮与 VM 不一致，再次点选同一行
            // 不会触发选中变化，编辑弹窗无法重新打开。
            var selectedId = IsEditorOpen ? Editor.Current?.Id ?? SelectedItem?.Id : SelectedItem?.Id;
            ApplyItems(result.Value);
            SetSelectedItem(selectedId is null ? null : Items.FirstOrDefault(item => item.Id == selectedId));
            PruneMultiSelection();
            ListError = "";
            _listErrorKind = TasksFeedbackKind.None;
            return;
        }
        if (result.Error!.Code == ErrorCodes.Canceled) return;
        ClearList();
        SetListError(TasksFeedbackKind.Api, TaskErrorLocalizer.Localize(result.Error), result.Error.CorrelationId);
    }

    // 按 Id 复用行对象：刷新只更新数据变化的行，集合只在身份或顺序变化时才改动，
    // 因此容器、滚动位置和多选状态都不必随着每次保存重建。
    private void ApplyItems(IReadOnlyList<TaskItemDto> tasks)
    {
        var existing = new Dictionary<Guid, TaskListItemViewModel>(Items.Count);
        foreach (var item in Items) existing.TryAdd(item.Id, item);
        var desired = new TaskListItemViewModel[tasks.Count];
        var alive = new HashSet<Guid>(tasks.Count);
        for (var index = 0; index < tasks.Count; index++)
        {
            var task = tasks[index];
            var item = existing.TryGetValue(task.Id, out var known) ? known : new TaskListItemViewModel(task, _text.UntitledTask);
            item.Update(task, _text.UntitledTask);
            desired[index] = item;
            alive.Add(task.Id);
        }
        for (var index = Items.Count - 1; index >= 0; index--)
            if (!alive.Contains(Items[index].Id)) Items.RemoveAt(index);

        // 每次移动都会触发集合通知；排序或筛选整体变化时改为一次重建，
        // 避免刷新退化成 O(n²) 次移动。
        var moves = 0;
        for (var index = 0; index < desired.Length; index++)
        {
            if (index < Items.Count && ReferenceEquals(Items[index], desired[index])) continue;
            var from = IndexOf(desired[index]);
            if (from < 0) { Items.Insert(index, desired[index]); continue; }
            Items.Move(from, index);
            if (++moves > 64)
            {
                Items.Clear();
                foreach (var item in desired) Items.Add(item);
                Calendar.Refresh(Items);
                return;
            }
        }
        Calendar.Refresh(Items);
    }

    private int IndexOf(TaskListItemViewModel item)
    {
        for (var index = 0; index < Items.Count; index++)
            if (ReferenceEquals(Items[index], item)) return index;
        return -1;
    }

    private void ClearList()
    {
        Items.Clear();
        SetSelectedItem(null);
        ClearMultiSelection();
        Calendar.Refresh(Items);
    }

    private void SetSelectedItem(TaskListItemViewModel? item) =>
        SetProperty(ref _selectedItem, item, nameof(SelectedItem));

    // 列表刷新后把已不在列表中的项从多选集合中剔除；对仍在列表中的项改用新容器实例，
    // 保证后续批量操作读取的是最新的 Revision。
    // 必须先按 Id 移除再整体替换：逐项 Add 会触发 CollectionChanged，视图会按索引
    // 增删 ListBox.SelectedItems，混在移除过程中容易与 SelectionChanged 回环交错；
    // 移除阶段只做 Remove，替换阶段只做 Clear + Add，两条同步路径互不交叠。
    private void PruneMultiSelection()
    {
        if (SelectedTasks.Count == 0) return;
        var removed = 0;
        for (var index = SelectedTasks.Count - 1; index >= 0; index--)
        {
            if (Items.All(item => item.Id != SelectedTasks[index].Id))
            {
                SelectedTasks.RemoveAt(index);
                removed++;
            }
        }
        if (removed == SelectedTasks.Count) return;
        var replacements = SelectedTasks.Select(item => Items.First(current => current.Id == item.Id)).ToArray();
        if (SelectedTasks.SequenceEqual(replacements)) return;
        SelectedTasks.Clear();
        foreach (var item in replacements) SelectedTasks.Add(item);
    }

    // Esc 与“无 Ctrl 点击回到单选”共用的多选出口。
    public void ClearMultiSelection()
    {
        if (SelectedTasks.Count > 0) SelectedTasks.Clear();
    }

    private void OnSelectedTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 单选不再进入 SelectedTasks，这里只需同步多选状态与批量命令可用性。
        NotifySelectionState();
    }

    private void NotifySelectionState()
    {
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(ShowViewToggle));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(SelectionArchiveLabel));
        OnPropertyChanged(nameof(SelectionDeleteLabel));
        ArchiveSelectionCommand.NotifyCanExecuteChanged();
        DeleteSelectionCommand.NotifyCanExecuteChanged();
    }

    private void NotifyListState()
    {
        OnPropertyChanged(nameof(IsListEmpty));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasListError));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CountLabel));
    }

    private void NotifyCommands()
    {
        NewCommand.NotifyCanExecuteChanged();
        SelectCommand.NotifyCanExecuteChanged();
        BackToListCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        ToggleCommand.NotifyCanExecuteChanged();
        ToggleCompletedCommand.NotifyCanExecuteChanged();
        ArchiveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsArchived));
        OnPropertyChanged(nameof(ArchiveLabel));
        DeleteCommand.NotifyCanExecuteChanged();
        ReloadCommand.NotifyCanExecuteChanged();
    }

    private void ShowError(OperationError error)
    {
        Message = "";
        _messageKind = TasksFeedbackKind.None;
        HasConflict = error.Code == ErrorCodes.Conflict;
        SetError(TasksFeedbackKind.Api, TaskErrorLocalizer.Localize(error, Editor.Current is null ? null : Editor.Constraints), error.CorrelationId);
    }

    private string Report(Exception exception)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        try { _diagnostics.Report(correlationId, exception); }
        catch { /* A diagnostics failure must not replace the original UI failure. */ }
        return correlationId;
    }

    private void SubscribeConnectionStatus()
    {
        if (_connectionStatus is null || _connectionSubscribed) return;
        _connectionSubscribed = true;
        _connectionStatus.Changed += OnConnectionStatusChanged;
        ApplyConnectionStatus(_connectionStatus.Current);
    }

    private void OnConnectionStatusChanged(object? sender, EventArgs e)
    {
        if (_disposed || _connectionStatus is null) return;
        if (_dispatcher.CheckAccess())
        {
            ApplyConnectionStatus(_connectionStatus.Current);
            return;
        }
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed && _connectionStatus is not null) ApplyConnectionStatus(_connectionStatus.Current);
        });
    }

    private async Task RefreshConnectionStatusAsync()
    {
        if (_connectionStatus is null || _disposed) return;
        try
        {
            await _connectionStatus.RefreshAsync(_lifetime.Token);
            var current = _connectionStatus.Current;
            await _dispatcher.InvokeAsync(() => ApplyConnectionStatus(current));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex); }
    }

    private async Task RetryConnectionAsync()
    {
        if (_connectionStatus is null || _disposed) return;
        try
        {
            // RetryAsync 内部完成同步并刷新一次状态，Changed 事件会更新横幅，这里不再重复读取。
            await _connectionStatus.RetryAsync(_lifetime.Token);
            await LoadAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex); }
    }

    private void ApplyConnectionStatus(TasksConnectionStatus status)
    {
        _connectionState = status;
        ConnectionBannerVisible = status.IsDisconnected;
        ConnectionBannerTitle = status.IsDisconnected
            ? TaskLocalization.Localize("Tasks.Connection.Title", "服务器未连接")
            : "";
        ConnectionBannerDetail = status.IsDisconnected ? BuildConnectionBannerDetail(status) : "";
    }

    private static string BuildConnectionBannerDetail(TasksConnectionStatus status)
    {
        var reason = status.Reason switch
        {
            TasksConnectionFailureReason.NetworkUnavailable => TaskLocalization.Localize("Tasks.Connection.Reason.Network", "网络不可用"),
            TasksConnectionFailureReason.RequestTimeout => TaskLocalization.Localize("Tasks.Connection.Reason.Timeout", "请求超时"),
            TasksConnectionFailureReason.ServerUnavailable => TaskLocalization.Localize("Tasks.Connection.Reason.Server", "服务器不可用"),
            _ => TaskLocalization.Localize("Tasks.Connection.Reason.Unknown", "无法连接服务器")
        };
        return status.LastSuccessAtUtc is { } last
            ? TaskLocalization.Format("Tasks.Connection.Detail", "{0} · 最近成功同步：{1}", reason,
                last.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : TaskLocalization.Format("Tasks.Connection.Detail.NoSuccess", "{0} · 尚未成功同步", reason);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!_dispatcher.CheckAccess())
        {
            _ = _dispatcher.InvokeAsync(RefreshLocalizedText);
            return;
        }
        RefreshLocalizedText();
    }

    private void RefreshLocalizedText()
    {
        if (IsBusy && _busyKind != TasksFeedbackKind.None)
            BusyFeedback = RenderBusy(_busyKind);
        if (_listErrorKind != TasksFeedbackKind.None)
            ListError = RenderError(_listErrorKind, _listErrorApiMessage, _listErrorCorrelationId);
        if (_errorKind != TasksFeedbackKind.None)
            Error = RenderError(_errorKind, _errorApiMessage, _errorCorrelationId);
        if (_messageKind != TasksFeedbackKind.None)
            Message = RenderMessage();
        if (_connectionState is { IsDisconnected: true } connection) ApplyConnectionStatus(connection);
        OnPropertyChanged(nameof(ConnectionRetryLabel));
        Editor.RefreshLocalizedText();
        RebuildListTitles();
        Calendar.RefreshLocalizedText();
        NotifyListState();
    }

    private string RenderBusy(TasksFeedbackKind kind) => kind switch
    {
        TasksFeedbackKind.Loading => TaskLocalization.Localize("Tasks.Loading", "正在读取任务…"),
        TasksFeedbackKind.Saving => TaskLocalization.Localize("Tasks.Busy.Saving", "正在保存任务…"),
        TasksFeedbackKind.Updating => TaskLocalization.Localize("Tasks.Busy.Updating", "正在更新任务状态…"),
        TasksFeedbackKind.Deleting => TaskLocalization.Localize("Tasks.Busy.Deleting", "正在删除任务…"),
        TasksFeedbackKind.Reloading => TaskLocalization.Localize("Tasks.Busy.Reloading", "正在重新加载任务…"),
        _ => string.Empty
    };

    private string RenderError(TasksFeedbackKind kind, string? apiMessage, string? correlationId)
    {
        var message = kind switch
        {
            TasksFeedbackKind.Api => apiMessage ?? string.Empty,
            TasksFeedbackKind.LoadFailed => TaskLocalization.Localize("Tasks.Error.LoadFailed", "无法加载任务，请刷新后重试。"),
            TasksFeedbackKind.OpenFailed => TaskLocalization.Localize("Tasks.Error.OpenFailed", "任务加载失败，请重试。"),
            TasksFeedbackKind.SaveFailed => TaskLocalization.Localize("Tasks.Error.SaveFailed", "保存未完成。请刷新列表确认后再试。"),
            TasksFeedbackKind.ToggleFailed => TaskLocalization.Localize("Tasks.Error.ToggleFailed", "状态修改未完成，请重新加载确认。"),
            TasksFeedbackKind.DateMoveFailed => TaskLocalization.Localize("Tasks.Error.DateMoveFailed", "改期未完成，请重新加载确认。"),
            TasksFeedbackKind.DeleteFailed => TaskLocalization.Localize("Tasks.Error.DeleteFailed", "删除未完成，请刷新列表确认。"),
            TasksFeedbackKind.ReloadFailed => TaskLocalization.Localize("Tasks.Error.ReloadFailed", "重新加载失败，编辑内容已保留。"),
            _ => string.Empty
        };
        return string.IsNullOrEmpty(correlationId)
            ? message
            : message + TaskLocalization.Format("Tasks.Error.Diagnostic", "（诊断编号 {0}）", correlationId);
    }

    private string RenderMessage() => _messageKind switch
    {
        TasksFeedbackKind.Reloaded => TaskLocalization.Localize("Tasks.Message.Reloaded", "已重新加载"),
        TasksFeedbackKind.SettingsText => _messageSettingsText ?? string.Empty,
        _ => string.Empty
    };

    private enum TasksFeedbackKind
    {
        None,
        Loading,
        Saving,
        Updating,
        Deleting,
        Reloading,
        Api,
        LoadFailed,
        OpenFailed,
        SaveFailed,
        ToggleFailed,
        DateMoveFailed,
        DeleteFailed,
        ReloadFailed,
        Reloaded,
        SettingsText
    }

    private void ApplySettings(IReadOnlyDictionary<string, object?> values)
    {
        if (_disposed) return;
        _confirmDelete = ReadBoolean(values, "tasks.confirmDelete", _confirmDelete);
        _confirmUnsaved = ReadBoolean(values, "tasks.confirmUnsaved", _confirmUnsaved);
        _showCharacterCount = ReadBoolean(values, "tasks.showCharacterCount", _showCharacterCount);
        _autoSwitchToAllOnHidden = ReadBoolean(values, "tasks.autoSwitchToAllOnHidden", _autoSwitchToAllOnHidden);

        if (!_defaultFilterApplied)
        {
            if (!_archivedOnly)
            {
                var filter = ReadString(values, "tasks.defaultFilter", "All") switch { "Open" => 1, "Completed" => 2, _ => 0 };
                if (_filter != filter)
                {
                    _filter = filter;
                    OnPropertyChanged(nameof(FilterIndex));
                }
            }
            _defaultFilterApplied = true;
        }

        var sortOrder = ReadString(values, "tasks.sortOrder", _sortOrder.ToString()) switch
        {
            "CreatedAsc" => TaskSortOrder.CreatedAsc,
            "TitleAsc" => TaskSortOrder.TitleAsc,
            "TitleDesc" => TaskSortOrder.TitleDesc,
            _ => TaskSortOrder.CreatedDesc
        };
        var sortChanged = _sortOrder != sortOrder;
        _sortOrder = sortOrder;

        var previousUntitled = _text.UntitledTask;
        _text = new(
            ReadString(values, "ui.text.emptyAllTitle", TaskTextSettings.Defaults.EmptyAllTitle),
            ReadString(values, "ui.text.emptyAllDescription", TaskTextSettings.Defaults.EmptyAllDescription),
            ReadString(values, "ui.text.emptyOpenTitle", TaskTextSettings.Defaults.EmptyOpenTitle),
            ReadString(values, "ui.text.emptyOpenDescription", TaskTextSettings.Defaults.EmptyOpenDescription),
            ReadString(values, "ui.text.emptyCompletedTitle", TaskTextSettings.Defaults.EmptyCompletedTitle),
            ReadString(values, "ui.text.emptyCompletedDescription", TaskTextSettings.Defaults.EmptyCompletedDescription),
            ReadString(values, "ui.text.untitledTask", TaskTextSettings.Defaults.UntitledTask),
            ReadString(values, "ui.text.saveSuccess", TaskTextSettings.Defaults.SaveSuccess),
            ReadString(values, "ui.text.deleteSuccess", TaskTextSettings.Defaults.DeleteSuccess),
            ReadString(values, "ui.text.completedSuccess", TaskTextSettings.Defaults.CompletedSuccess),
            ReadString(values, "ui.text.restoredSuccess", TaskTextSettings.Defaults.RestoredSuccess));
        EditorPaneWidth = ReadDouble(values, "tasks.layout.editorPaneWidth", 480);
        PaneGap = ReadDouble(values, "tasks.layout.paneGap", 24);
        OnPropertyChanged(nameof(EditorPaneWidth));
        OnPropertyChanged(nameof(PaneGap));
        _layout = new(
            ReadDouble(values, "tasks.layout.compactBreakpoint", TasksLayoutSettings.Defaults.CompactBreakpoint),
            ReadDouble(values, "tasks.editor.compactActionsWidth", TasksLayoutSettings.Defaults.CompactActionsWidth),
            ReadDouble(values, "tasks.editor.compactActionsHeight", TasksLayoutSettings.Defaults.CompactActionsHeight),
            ReadDouble(values, "tasks.list.minColumnWidth", TasksLayoutSettings.Defaults.ListMinColumnWidth),
            ReadDouble(values, "tasks.editor.notesMinHeight", TasksLayoutSettings.Defaults.NotesMinHeight),
            ReadDouble(values, "tasks.button.minWidth", TasksLayoutSettings.Defaults.TaskButtonMinWidth),
            ReadDouble(values, "tasks.button.minHeight", TasksLayoutSettings.Defaults.TaskButtonMinHeight));

        foreach (var name in new[]
        {
            nameof(ShowCharacterCount),
            nameof(CompactBreakpoint),
            nameof(CompactActionsWidth),
            nameof(CompactActionsHeight),
            nameof(ListMinColumnWidth),
            nameof(NotesMinHeight),
            nameof(TaskButtonMinWidth),
            nameof(TaskButtonMinHeight),
            nameof(EmptyTitle),
            nameof(EmptyDescription),
            nameof(ListTitle)
        })
            OnPropertyChanged(name);

        if (previousUntitled != _text.UntitledTask) RebuildListTitles();
        if (sortChanged && _defaultFilterApplied) LoadCommand.Execute(null);
    }

    private void RebuildListTitles()
    {
        // 语言切换只改变展示串：原地刷新每一行，不重建集合，选择与滚动都保留。
        foreach (var item in Items) item.RefreshLocalizedText(_text.UntitledTask);
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, object?> values, string id, bool fallback) =>
        values.TryGetValue(id, out var value) && value is bool boolean ? boolean : fallback;

    private static double ReadDouble(IReadOnlyDictionary<string, object?> values, string id, double fallback) =>
        values.TryGetValue(id, out var value) && value is not null
            ? Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)
            : fallback;

    private static string ReadString(IReadOnlyDictionary<string, object?> values, string id, string fallback) =>
        values.TryGetValue(id, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text : fallback;

    private sealed record TaskTextSettings(
        string EmptyAllTitle,
        string EmptyAllDescription,
        string EmptyOpenTitle,
        string EmptyOpenDescription,
        string EmptyCompletedTitle,
        string EmptyCompletedDescription,
        string UntitledTask,
        string SaveSuccess,
        string DeleteSuccess,
        string CompletedSuccess,
        string RestoredSuccess)
    {
        internal static TaskTextSettings Defaults { get; } = new(
            "这里还没有任务",
            "新建一项任务，给今天一个开始。",
            "没有未完成任务",
            "新建任务或恢复一项任务后，会显示在这里。",
            "还没有已完成的任务",
            "完成一项任务后，会显示在这里。",
            "未命名任务",
            "已保存到此电脑",
            "任务已删除",
            "已标记完成",
            "已恢复为未完成");
    }

    private sealed record TasksLayoutSettings(
        double CompactBreakpoint,
        double CompactActionsWidth,
        double CompactActionsHeight,
        double ListMinColumnWidth,
        double NotesMinHeight,
        double TaskButtonMinWidth,
        double TaskButtonMinHeight)
    {
        internal static TasksLayoutSettings Defaults { get; } = new(920, 480, 680, 300, 128, 96, 40);
    }

    private async Task RefreshFromChangeAsync()
    {
        try
        {
            while(_changePending && !_disposed)
            {
            _changePending=false;
            await Task.Delay(60,_lifetime.Token);
            if (IsBusy)await _idle.Task;
            if(_disposed)return;
            await LoadAsync(silent: true);
            if (Editor.Current is { } current)
            {
                var result=await _api.GetAsync(current.Id,_lifetime.Token);
                if (_disposed || Editor.Current?.Id != current.Id) continue;
                if (result.IsSuccess && result.Value.Revision >= Math.Max(Editor.Current.Revision, _archivedVersion?.Id == current.Id ? _archivedVersion.Revision : 0))
                {
                    _archivedVersion = result.Value.IsArchived && Editor.IsDirty ? result.Value : null;
                    if (!Editor.IsDirty) LoadEditor(result.Value);
                    NotifyCommands();
                }
                else if (result.Error?.Code == ErrorCodes.NotFound && !Editor.IsDirty) LoadEditor(null);
            }
            }
        }
        catch(OperationCanceledException) when(_lifetime.IsCancellationRequested){}
        catch(Exception ex){Report(ex);}
        finally{_changeRefresh=false;}
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        _changeSubscription?.Dispose();
        if (_connectionSubscribed && _connectionStatus is not null)
        {
            _connectionStatus.Changed -= OnConnectionStatusChanged;
            _connectionSubscribed = false;
        }
        MosaicLocalizationManager.LanguageChanged -= OnLanguageChanged;
        _settingsTarget?.Detach();
        _lifetime.Cancel();
        _query?.Cancel();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
