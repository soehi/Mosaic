namespace Mosaic.Tasks.Wpf.Internal;

// 月历格：日期、是否本月/今天与当日任务都是快照；翻月或刷新时整体重建，
// 不在格上做增量更新，避免 42 格各自维护一份状态。
internal sealed class CalendarDayViewModel
{
    private const int MaxVisibleTasks = 3;

    internal CalendarDayViewModel(DateOnly date, bool isCurrentMonth, bool isToday, IReadOnlyList<TaskListItemViewModel> tasks)
    {
        Date = date;
        IsCurrentMonth = isCurrentMonth;
        IsToday = isToday;
        Tasks = tasks;
        VisibleTasks = tasks.Count > MaxVisibleTasks ? tasks.Take(MaxVisibleTasks).ToArray() : tasks;
    }

    public DateOnly Date { get; }
    public int Day => Date.Day;
    public bool IsCurrentMonth { get; }
    public bool IsToday { get; }
    public IReadOnlyList<TaskListItemViewModel> Tasks { get; }
    public IReadOnlyList<TaskListItemViewModel> VisibleTasks { get; }
    public bool HasOverflow => Tasks.Count > MaxVisibleTasks;
    public int OverflowCount => Math.Max(0, Tasks.Count - MaxVisibleTasks);
    public string OverflowLabel => TaskLocalization.Format("Tasks.Calendar.More", "+{0}", OverflowCount);
    public string DayLabel => $"{Date.Year:D4}-{Date.Month:D2}-{Date.Day:D2}";
    public string AddLabel => TaskLocalization.Format("Tasks.Calendar.AddOnDate", "在 {0} 新建任务", DayLabel);
    public string DayAutomationId => $"CalendarDay_{DayLabel}";
    public string AddAutomationId => $"CalendarAdd_{DayLabel}";
}
