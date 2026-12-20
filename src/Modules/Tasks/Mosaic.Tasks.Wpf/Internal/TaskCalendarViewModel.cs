using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Mosaic.Tasks.Wpf.Internal;

// 任务页月历：只按本地计划日期分组展示，不发起查询、不改期；
// 翻月与刷新都重建 42 格网格（周日→周六 7 列），今日高亮按本机日期判定。
internal sealed class TaskCalendarViewModel : ObservableObject
{
    private const int Weeks = 6;
    private const int DaysPerWeek = 7;

    private readonly Action<TaskListItemViewModel> _selectTask;
    private readonly Action<DateOnly> _addTask;
    private readonly Func<Guid, DateOnly?, Task<bool>> _moveTask;
    private readonly Func<DateOnly> _today;
    private IReadOnlyList<TaskListItemViewModel> _items = [];
    private DateOnly _currentMonth;
    private bool _showNoDate;

    internal TaskCalendarViewModel(
        Action<TaskListItemViewModel> selectTask,
        Action<DateOnly> addTask,
        Func<Guid, DateOnly?, Task<bool>> moveTask,
        Func<DateOnly>? today = null)
    {
        _selectTask = selectTask;
        _addTask = addTask;
        _moveTask = moveTask;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _currentMonth = FirstOfMonth(Today);
        PreviousMonthCommand = new RelayCommand(() => MoveMonth(-1));
        NextMonthCommand = new RelayCommand(() => MoveMonth(1));
        TodayCommand = new RelayCommand(GoToToday);
        ToggleNoDateCommand = new RelayCommand(() => ShowNoDate = !ShowNoDate);
        SelectTaskCommand = new RelayCommand<TaskListItemViewModel?>(item =>
        {
            if (item is not null) _selectTask(item);
        });
        AddTaskCommand = new RelayCommand<DateOnly?>(date =>
        {
            if (date is { } value) _addTask(value);
        });
        // 拖放要等改期接口回包，命令本身异步；期间由 TasksViewModel 的 pending 集合防重入。
        MoveTaskCommand = new AsyncRelayCommand<CalendarTaskMoveRequest>(MoveTaskAsync);
        Rebuild();
    }

    public DateOnly Today => _today();
    public DateOnly CurrentMonth => _currentMonth;
    public IReadOnlyList<CalendarDayViewModel> Days { get; private set; } = [];
    public IReadOnlyList<TaskListItemViewModel> NoDateTasks { get; private set; } = [];
    public int NoDateCount => NoDateTasks.Count;
    // 没有无日期任务时日历页不显示「无日期」开关与区域，避免出现空的占位文案。
    public bool HasNoDateTasks => NoDateCount > 0;
    public int MonthTaskCount { get; private set; }
    public string MonthTitle => TaskLocalization.Format("Tasks.Calendar.MonthTitle", "{0}年{1}月", _currentMonth.Year, _currentMonth.Month);
    public string NoDateLabel => TaskLocalization.Format("Tasks.Calendar.NoDate", "无日期 ({0})", NoDateCount);
    public bool ShowNoDate
    {
        get => _showNoDate;
        set => SetProperty(ref _showNoDate, value);
    }

    public IRelayCommand PreviousMonthCommand { get; }
    public IRelayCommand NextMonthCommand { get; }
    public IRelayCommand TodayCommand { get; }
    public IRelayCommand ToggleNoDateCommand { get; }
    public IRelayCommand<TaskListItemViewModel?> SelectTaskCommand { get; }
    public IRelayCommand<DateOnly?> AddTaskCommand { get; }
    public IAsyncRelayCommand<CalendarTaskMoveRequest> MoveTaskCommand { get; }

    // 放置端只带任务 Id：行对象按 Id 从当前快照回查，过期快照不会把旧 Revision 写回接口。
    internal Task<bool> MoveTaskAsync(CalendarTaskMoveRequest? request)
    {
        if (request is null) return Task.FromResult(false);
        var item = _items.FirstOrDefault(entry => entry.Id == request.TaskId);
        return item is null ? Task.FromResult(false) : _moveTask(request.TaskId, request.Date);
    }

    internal void Refresh(IEnumerable<TaskListItemViewModel> items)
    {
        _items = items.ToArray();
        Rebuild();
    }

    internal void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(MonthTitle));
        OnPropertyChanged(nameof(NoDateLabel));
        Rebuild();
    }

    private void MoveMonth(int delta)
    {
        _currentMonth = FirstOfMonth(_currentMonth.AddMonths(delta));
        OnPropertyChanged(nameof(CurrentMonth));
        Rebuild();
    }

    private void GoToToday()
    {
        _currentMonth = FirstOfMonth(Today);
        OnPropertyChanged(nameof(CurrentMonth));
        Rebuild();
    }

    private void Rebuild()
    {
        var today = Today;
        var noDate = new List<TaskListItemViewModel>();
        var byDate = new Dictionary<DateOnly, List<TaskListItemViewModel>>();
        foreach (var item in _items)
        {
            if (item.Item.PlannedDateUtc is not { } date)
            {
                noDate.Add(item);
                continue;
            }
            if (!byDate.TryGetValue(date, out var tasks)) byDate[date] = tasks = [];
            tasks.Add(item);
        }

        // 每周从周日开始：取本月 1 日，向前回退到所在周的周日，固定 6 周共 42 格。
        var offset = (int)_currentMonth.DayOfWeek;
        var start = _currentMonth.AddDays(-offset);
        var days = new CalendarDayViewModel[Weeks * DaysPerWeek];
        for (var index = 0; index < days.Length; index++)
        {
            var date = start.AddDays(index);
            var tasks = byDate.TryGetValue(date, out var dayTasks) ? dayTasks.ToArray() : [];
            days[index] = new CalendarDayViewModel(
                date,
                date.Year == _currentMonth.Year && date.Month == _currentMonth.Month,
                date == today,
                tasks);
        }

        Days = days;
        NoDateTasks = noDate;
        MonthTaskCount = byDate.Where(pair => pair.Key.Year == _currentMonth.Year && pair.Key.Month == _currentMonth.Month).Sum(pair => pair.Value.Count);
        if (noDate.Count == 0 && _showNoDate) ShowNoDate = false;
        OnPropertyChanged(nameof(Days));
        OnPropertyChanged(nameof(NoDateTasks));
        OnPropertyChanged(nameof(NoDateCount));
        OnPropertyChanged(nameof(HasNoDateTasks));
        OnPropertyChanged(nameof(NoDateLabel));
        OnPropertyChanged(nameof(MonthTaskCount));
        OnPropertyChanged(nameof(MonthTitle));
    }

    private static DateOnly FirstOfMonth(DateOnly date) => new(date.Year, date.Month, 1);
}

// 拖放参数：目标日期为 null 表示拖进「无日期」区，等同于清除计划日期。
internal sealed record CalendarTaskMoveRequest(Guid TaskId, DateOnly? Date);
