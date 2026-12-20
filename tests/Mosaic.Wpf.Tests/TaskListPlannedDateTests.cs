using System.ComponentModel;
using System.Windows.Threading;
using Mosaic.Presentation.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class TaskListPlannedDateTests
{
    [Fact]
    public Task Planned_date_labels_follow_relative_days_and_language() => Sta.Run(async () =>
    {
        using var registration = MosaicLocalizationManager.Register(
            "tasks-planned-date-tests",
            language => TaskLocalization.Dictionary(language == MosaicLanguage.English));
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            await Verify(MosaicLanguage.Chinese, today, "今天", "明天", "逾期 2 天", "计划");
            await Verify(MosaicLanguage.English, today, "Today", "Tomorrow", "2 days overdue", "Planned");
        }
        finally
        {
            MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        }
    });

    private static async Task Verify(MosaicLanguage language, DateOnly today, string expectedToday, string expectedTomorrow, string expectedOverdue, string plannedWord)
    {
        MosaicLocalizationManager.SetLanguage(language);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        TaskListItemViewModel Row(DateOnly? planned)
        {
            var item = new TaskItemDto(Guid.NewGuid(), "任务", "", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1) { PlannedDateUtc = planned };
            return new TaskListItemViewModel(item, "未命名任务");
        }

        Assert.Equal(expectedToday, Row(today).PlannedDateLabel);
        Assert.True(Row(today).IsPlannedDateToday);
        Assert.Equal(expectedTomorrow, Row(today.AddDays(1)).PlannedDateLabel);

        var overdue = Row(today.AddDays(-2));
        Assert.True(overdue.IsPlannedDateOverdue);
        Assert.Equal(expectedOverdue, overdue.PlannedDateLabel);

        // 同年未来日期按月日显示；12 月内不存在同年未来日期，跳过该项。
        if (today.Month < 12)
        {
            var sameYear = new DateOnly(today.Year, 12, 31);
            var expectedSameYear = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                TaskLocalization.Localize("Tasks.List.PlannedDate", ""), sameYear);
            var future = Row(sameYear);
            Assert.Equal(expectedSameYear, future.PlannedDateLabel);
            Assert.False(future.IsPlannedDateToday);
            Assert.False(future.IsPlannedDateOverdue);
        }

        var nextYearDate = new DateOnly(today.Year + 1, 1, 5);
        var expectedNextYear = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            TaskLocalization.Localize("Tasks.List.PlannedDateWithYear", ""), nextYearDate);
        Assert.Equal(expectedNextYear, Row(nextYearDate).PlannedDateLabel);

        var undated = Row(null);
        Assert.False(undated.HasPlannedDate);
        Assert.Equal("", undated.PlannedDateLabel);
        Assert.DoesNotContain(plannedWord, undated.AccessibilityLabel);
        Assert.Contains(plannedWord, Row(today).AccessibilityLabel);
    }

    [Fact]
    public void Date_change_notifies_planned_date_display_properties()
    {
        var now = DateTimeOffset.UtcNow;
        var item = new TaskItemDto(Guid.NewGuid(), "任务", "", false, now, now, 1);
        var row = new TaskListItemViewModel(item, "未命名任务");
        var changed = new List<string>();
        ((INotifyPropertyChanged)row).PropertyChanged += (_, e) => changed.Add(e.PropertyName!);

        row.Update(item with { PlannedDateUtc = DateOnly.FromDateTime(DateTime.Now).AddDays(1) }, "未命名任务");

        Assert.True(row.HasPlannedDate);
        Assert.Contains(nameof(TaskListItemViewModel.PlannedDateLabel), changed);
        Assert.Contains(nameof(TaskListItemViewModel.HasPlannedDate), changed);
        Assert.Contains(nameof(TaskListItemViewModel.AccessibilityLabel), changed);
    }
}
