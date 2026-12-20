using System.ComponentModel;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Tasks.Wpf.Internal;

// 列表刷新按 Id 复用同一个行对象：容器、滚动位置与选择因此能保留。
// 已存在的行只在数据或界面语言真的变化时更新。
internal sealed class TaskListItemViewModel : INotifyPropertyChanged
{
    private TaskItemDto _item;
    private string _untitledTitle;
    internal TaskListItemViewModel(TaskItemDto item, string untitledTitle)
    {
        _item = item;
        _untitledTitle = untitledTitle;
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal TaskItemDto Item => _item;
    public Guid Id => _item.Id;
    public string Title => string.IsNullOrWhiteSpace(_item.Title) ? _untitledTitle : _item.Title;
    public bool IsCompleted => _item.IsCompleted;
    public long Revision => _item.Revision;
    public bool HasAttachments => _item.HasAttachments;
    public string CreatedLabel => TaskLocalization.Format(
        "Tasks.List.Created",
        "创建于 {0}",
        _item.CreatedAtUtc.LocalDateTime.ToString("MM-dd HH:mm"));
    public string CompletionLabel => TaskLocalization.Localize(
        IsCompleted ? "Tasks.FilterCompleted" : "Tasks.FilterOpen",
        IsCompleted ? "已完成" : "未完成");
    public string AttachmentLabel => TaskLocalization.AttachmentCountLabel(_item.AttachmentCount);
    public string CalendarAutomationId => $"CalendarTask_{Id:D}";
    public bool HasPlannedDate => _item.PlannedDateUtc is not null;
    public bool IsPlannedDateToday => _item.PlannedDateUtc is { } date && date == DateOnly.FromDateTime(DateTime.Now);
    public bool IsPlannedDateOverdue => _item.PlannedDateUtc is { } date && date < DateOnly.FromDateTime(DateTime.Now);
    // 列表行直接展示计划日期：今天/明天用相对词，逾期标出天数，其余按界面语言格式化日期。
    public string PlannedDateLabel => FormatPlannedDate(DateOnly.FromDateTime(DateTime.Now));
    public string PlannedDateAccessibilityLabel => HasPlannedDate
        ? TaskLocalization.Format("Tasks.List.PlannedAccessibility", "计划 {0}", PlannedDateLabel)
        : "";
    public string AccessibilityLabel
    {
        get
        {
            var detail = HasAttachments ? AttachmentLabel : CreatedLabel;
            return HasPlannedDate
                ? TaskLocalization.Format(
                    "Tasks.List.AccessibilityPlanned",
                    "{0}，{1}，{2}，{3}",
                    Title,
                    CompletionLabel,
                    PlannedDateAccessibilityLabel,
                    detail)
                : TaskLocalization.Format("Tasks.List.Accessibility", "{0}，{1}，{2}", Title, CompletionLabel, detail);
        }
    }

    private string FormatPlannedDate(DateOnly today)
    {
        if (_item.PlannedDateUtc is not { } date) return "";
        var offset = date.DayNumber - today.DayNumber;
        if (offset == 0) return TaskLocalization.Localize("Tasks.List.PlannedToday", "今天");
        if (offset == 1) return TaskLocalization.Localize("Tasks.List.PlannedTomorrow", "明天");
        if (offset < 0) return TaskLocalization.Format("Tasks.List.PlannedOverdue", "逾期 {0} 天", -offset);
        // 日期格式串固定按不变文化格式化，避免英文 "MMM d" 在中文系统区域下输出混合文本。
        var pattern = date.Year == today.Year
            ? TaskLocalization.Localize("Tasks.List.PlannedDate", "{0:M月d日}")
            : TaskLocalization.Localize("Tasks.List.PlannedDateWithYear", "{0:yyyy年M月d日}");
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, date);
    }

    internal void Update(TaskItemDto item, string untitledTitle)
    {
        if (ReferenceEquals(_item, item) && string.Equals(_untitledTitle, untitledTitle, StringComparison.Ordinal)) return;
        if (_item == item && string.Equals(_untitledTitle, untitledTitle, StringComparison.Ordinal)) return;
        _item = item;
        _untitledTitle = untitledTitle;
        NotifyText();
    }

    // 语言切换不会改变数据，只会改变展示串，因此单独刷新文本而不触碰集合。
    internal void RefreshLocalizedText(string untitledTitle)
    {
        _untitledTitle = untitledTitle;
        NotifyText();
    }

    private void NotifyText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(Revision));
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CreatedLabel));
        OnPropertyChanged(nameof(CompletionLabel));
        OnPropertyChanged(nameof(AttachmentLabel));
        OnPropertyChanged(nameof(HasPlannedDate));
        OnPropertyChanged(nameof(IsPlannedDateToday));
        OnPropertyChanged(nameof(IsPlannedDateOverdue));
        OnPropertyChanged(nameof(PlannedDateLabel));
        OnPropertyChanged(nameof(PlannedDateAccessibilityLabel));
        OnPropertyChanged(nameof(AccessibilityLabel));
    }

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}