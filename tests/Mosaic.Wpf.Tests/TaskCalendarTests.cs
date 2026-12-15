using System.Windows.Threading;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Shell.Wpf;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Wpf.Tests;

[Collection(UiLocalizationCollection.Name)]
public sealed class TaskCalendarTests
{
    [Fact]
    public Task Calendar_grid_has_six_weeks_from_sunday_and_marks_today() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("今天", today));
        api.Tasks.Add(MakeTask("无日期", null));
        await using var model = Model(api);
        await model.InitializeAsync();

        var calendar = model.Calendar;
        Assert.Equal(42, calendar.Days.Count);
        Assert.Equal(DayOfWeek.Sunday, calendar.Days[0].Date.DayOfWeek);
        for (var index = 1; index < calendar.Days.Count; index++)
            Assert.Equal(calendar.Days[index - 1].Date.AddDays(1), calendar.Days[index].Date);

        var todayCell = Assert.Single(calendar.Days, day => day.IsToday);
        Assert.Equal(today, todayCell.Date);
        Assert.Contains(today.Year.ToString(), calendar.MonthTitle);
        Assert.Contains(today.Month.ToString(), calendar.MonthTitle);
    });

    [Fact]
    public Task Calendar_groups_tasks_by_planned_date_and_counts_the_undated() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var firstOfMonth = new DateOnly(today.Year, today.Month, 1);
        var api = new Api();
        api.Tasks.Add(MakeTask("今日任务", today));
        api.Tasks.Add(MakeTask("月初任务", firstOfMonth));
        api.Tasks.Add(MakeTask("无日期任务", null));
        await using var model = Model(api);
        await model.InitializeAsync();

        var calendar = model.Calendar;
        var todayCell = Assert.Single(calendar.Days, day => day.IsToday);
        Assert.Equal("今日任务", Assert.Single(todayCell.Tasks).Title);
        var monthStart = Assert.Single(calendar.Days, day => day.Date == firstOfMonth);
        Assert.Contains(monthStart.Tasks, task => task.Title == "月初任务");
        Assert.Equal(1, calendar.NoDateCount);
        Assert.Equal("无日期任务", Assert.Single(calendar.NoDateTasks).Title);
        Assert.DoesNotContain(calendar.Days.SelectMany(day => day.Tasks), task => task.Title == "无日期任务");

        calendar.ShowNoDate = true;
        Assert.True(calendar.ShowNoDate);
    });

    [Fact]
    public Task Calendar_day_cell_shows_at_most_three_tasks_and_an_overflow_count() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        for (var index = 0; index < 4; index++) api.Tasks.Add(MakeTask($"任务{index}", today));
        await using var model = Model(api);
        await model.InitializeAsync();

        var cell = Assert.Single(model.Calendar.Days, day => day.IsToday);
        Assert.Equal(3, cell.VisibleTasks.Count);
        Assert.True(cell.HasOverflow);
        Assert.Equal(1, cell.OverflowCount);
        Assert.Equal("+1", cell.OverflowLabel);
    });

    [Fact]
    public Task Calendar_previous_next_and_today_commands_move_the_month() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var firstOfMonth = new DateOnly(today.Year, today.Month, 1);
        await using var model = Model(new Api());
        await model.InitializeAsync();
        var calendar = model.Calendar;

        calendar.NextMonthCommand.Execute(null);
        Assert.Equal(firstOfMonth.AddMonths(1), calendar.CurrentMonth);
        calendar.PreviousMonthCommand.Execute(null);
        Assert.Equal(firstOfMonth, calendar.CurrentMonth);
        calendar.PreviousMonthCommand.Execute(null);
        Assert.Equal(firstOfMonth.AddMonths(-1), calendar.CurrentMonth);
        calendar.TodayCommand.Execute(null);
        Assert.Equal(firstOfMonth, calendar.CurrentMonth);
    });

    [Fact]
    public Task Calendar_add_opens_the_editor_prefilled_and_saves_that_planned_date() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = new DateOnly(today.Year, today.Month, Math.Min(today.Day, 20));
        var api = new Api();
        await using var model = Model(api);
        await model.InitializeAsync();

        model.Calendar.AddTaskCommand.Execute(target);
        Assert.True(model.IsEditorOpen);
        Assert.Equal(target, model.Editor.PlannedDate);
        Assert.Contains(target.ToString("yyyy-MM-dd"), model.Editor.PlannedDateLabel);

        model.Editor.Title = "从日历新建";
        await model.SaveCommand.ExecuteAsync(null);
        var request = Assert.Single(api.Created);
        Assert.Equal(target, request.PlannedDateUtc);
        Assert.False(model.IsEditorOpen);
    });

    [Fact]
    public Task Plain_new_task_sends_no_planned_date() => Sta.Run(async () =>
    {
        var api = new Api();
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.NewCommand.ExecuteAsync(null);
        Assert.Null(model.Editor.PlannedDate);
        model.Editor.Title = "普通新建";
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Null(Assert.Single(api.Created).PlannedDateUtc);
    });

    [Fact]
    public Task Editing_an_existing_task_does_not_rewrite_its_planned_date() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("已有任务", today));
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        Assert.Equal(today, model.Editor.PlannedDate);
        model.Editor.Title = "已有任务（改）";
        await model.SaveCommand.ExecuteAsync(null);

        var update = Assert.Single(api.Updated);
        Assert.False(update.PlannedDateSpecified);
    });

    private static TaskItemDto MakeTask(string title, DateOnly? plannedDate)
    {
        var now = DateTimeOffset.UtcNow;
        return new TaskItemDto(Guid.NewGuid(), title, "", false, now, now, 1) { PlannedDateUtc = plannedDate };
    }

    private static TasksViewModel Model(ITasksApi api) =>
        new(api, new UiDispatcher(Dispatcher.CurrentDispatcher), new Dialogs(), new Diagnostics());

    private sealed class Dialogs : IUserDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task<bool> ConfirmDeleteAsync(string title) => Task.FromResult(false);
        public Task<UnsavedChoice> AskUnsavedChangesAsync() => Task.FromResult(UnsavedChoice.Cancel);
        public Task ShowErrorAsync(string message) => Task.CompletedTask;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        public void Report(string correlationId, Exception exception) { }
    }

    private sealed class Api : ITasksApi
    {
        internal List<TaskItemDto> Tasks { get; } = [];
        internal List<CreateTaskRequest> Created { get; } = [];
        internal List<UpdateTaskRequest> Updated { get; } = [];

        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            var now = DateTimeOffset.UtcNow;
            var created = new TaskItemDto(Guid.NewGuid(), request.Title.Trim(), request.Notes, request.IsCompleted, now, now, 1)
            {
                PlannedDateUtc = request.PlannedDateUtc
            };
            Tasks.Insert(0, created);
            return Task.FromResult(OperationResult<TaskItemDto>.Success(created));
        }

        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Tasks.Single(task => task.Id == id)));

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Updated.Add(request);
            var index = Tasks.FindIndex(task => task.Id == request.Id);
            var updated = Tasks[index] with { Title = request.Title.Trim(), Notes = request.Notes, Revision = request.ExpectedRevision + 1 };
            if (request.PlannedDateSpecified) updated = updated with { PlannedDateUtc = request.PlannedDateUtc };
            Tasks[index] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }

        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default)
        {
            var index = Tasks.FindIndex(task => task.Id == request.Id);
            var updated = Tasks[index] with { IsCompleted = request.IsCompleted, Revision = request.ExpectedRevision + 1 };
            Tasks[index] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }

        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Tasks.Single(task => task.Id == request.Id)));

        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default)
        {
            Tasks.RemoveAll(task => task.Id == request.Id);
            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskCountsDto>.Success(new(Tasks.Count, Tasks.Count(task => !task.IsCompleted))));

        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskConstraintsDto>.Success(new(200, 20_000, true, false, 1, 50, 10)));
    }
}
