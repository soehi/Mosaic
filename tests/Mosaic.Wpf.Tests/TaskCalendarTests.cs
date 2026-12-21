using System.Windows;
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
    public void Calendar_today_follows_the_local_date_after_midnight()
    {
        var current = new DateOnly(2026, 12, 31);
        var calendar = new TaskCalendarViewModel(_ => { }, _ => { }, (_, _) => Task.FromResult(true), () => current);
        Assert.Equal(current, calendar.Today);
        Assert.Equal(current, Assert.Single(calendar.Days, day => day.IsToday).Date);

        current = new DateOnly(2027, 1, 1);
        Assert.Equal(current, calendar.Today);
        calendar.Refresh([]);
        Assert.Equal(current, Assert.Single(calendar.Days, day => day.IsToday).Date);

        calendar.PreviousMonthCommand.Execute(null);
        Assert.Equal(new DateOnly(2026, 11, 1), calendar.CurrentMonth);
        calendar.TodayCommand.Execute(null);
        Assert.Equal(new DateOnly(2027, 1, 1), calendar.CurrentMonth);
    }

    [Fact]
    public Task Drag_move_exception_rolls_back_and_uses_reschedule_message() => Sta.Run(async () =>
    {
        MosaicLocalizationManager.SetLanguage(MosaicLanguage.Chinese);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var task = MakeTask("改期失败", today);
        var api = new Api();
        api.Tasks.Add(task);
        api.PlannedDateException = new InvalidOperationException("boom");
        await using var model = Model(api);
        await model.InitializeAsync();

        var moved = await model.MoveTaskToDateAsync(task.Id, today.AddDays(1));

        Assert.False(moved);
        Assert.Contains("改期未完成", model.Error);
        Assert.Equal(today, model.Items.Single(item => item.Id == task.Id).Item.PlannedDateUtc);
    });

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
        Assert.True(calendar.HasNoDateTasks);
    });

    [Fact]
    public Task Calendar_hides_the_no_date_area_when_no_undated_tasks_exist() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("有日期任务", today));
        await using (var onlyDated = Model(api))
        {
            await onlyDated.InitializeAsync();
            Assert.Equal(0, onlyDated.Calendar.NoDateCount);
            Assert.False(onlyDated.Calendar.HasNoDateTasks);
        }

        api.Tasks.Add(MakeTask("无日期任务", null));
        await using var model = Model(api);
        await model.InitializeAsync();
        var calendar = model.Calendar;
        Assert.True(calendar.HasNoDateTasks);
        calendar.ShowNoDate = true;
        var id = api.Tasks.Single(task => task.PlannedDateUtc is null).Id;
        await model.MoveTaskToDateAsync(id, today.AddDays(1));

        // 无日期任务改期后，展开状态同步复位，区域与开关一并隐藏。
        Assert.False(calendar.HasNoDateTasks);
        Assert.False(calendar.ShowNoDate);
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
        // 编辑已内嵌在任务页：保存后保持编辑会话打开。
        Assert.True(model.IsEditorOpen);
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

    [Fact]
    public Task Calendar_drag_move_reschedules_the_task_to_the_dropped_day() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(1);
        var api = new Api();
        api.Tasks.Add(MakeTask("待改期", null));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;

        await model.Calendar.MoveTaskCommand.ExecuteAsync(new CalendarTaskMoveRequest(id, target));

        var call = Assert.Single(api.PlannedDates);
        Assert.Equal((id, (DateOnly?)target, 1L), call);
        Assert.Contains("待改期", Assert.Single(model.Calendar.Days, day => day.Date == target).Tasks.Select(task => task.Title));
        Assert.Equal(0, model.Calendar.NoDateCount);
        Assert.Equal(target, model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
    });

    [Fact]
    public Task Editor_changes_the_planned_date_through_the_set_planned_date_api() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(1);
        var api = new Api();
        api.Tasks.Add(MakeTask("改期任务", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.PlannedDatePicker = target.ToDateTime(TimeOnly.MinValue);
        Assert.Equal(target, model.Editor.PlannedDate);
        Assert.True(model.Editor.IsDirty);
        await model.SaveCommand.ExecuteAsync(null);

        // 内容没改，不应再走 UpdateTaskRequest；日期单独提交且带原 Revision。
        Assert.Empty(api.Updated);
        Assert.Equal((id, (DateOnly?)target, 1L), Assert.Single(api.PlannedDates));
        Assert.Equal(target, model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        // 编辑已内嵌在任务页：保存后保持编辑会话打开。
        Assert.True(model.IsEditorOpen);
    });

    [Fact]
    public Task Editor_clears_the_planned_date() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("清除日期", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        Assert.True(model.Editor.ClearPlannedDateCommand.CanExecute(null));
        model.Editor.ClearPlannedDateCommand.Execute(null);
        Assert.Null(model.Editor.PlannedDate);
        Assert.False(model.Editor.ClearPlannedDateCommand.CanExecute(null));
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal((id, (DateOnly?)null, 1L), Assert.Single(api.PlannedDates));
        Assert.Null(model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        Assert.Equal(1, model.Calendar.NoDateCount);
        // 编辑已内嵌在任务页：保存后保持编辑会话打开。
        Assert.True(model.IsEditorOpen);
    });

    [Fact]
    public Task Drag_move_conflict_rolls_back_the_row_and_reloads_silently() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("冲突任务", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;
        var listCalls = api.ListCalls;
        api.PlannedDateResult = (_, _, _) =>
            OperationResult<TaskItemDto>.Failure(new OperationError(ErrorCodes.Conflict, "任务已被其他窗口修改", MessageKey: "Tasks.Error.Conflict"));

        var moved = await model.MoveTaskToDateAsync(id, today.AddDays(2));

        Assert.False(moved);
        Assert.Single(api.PlannedDates);
        // 乐观值已回滚到原日期，未写进本地行。
        Assert.Equal(today, model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        // Revision 冲突静默重取列表对账，不再刷新出成功提示。
        Assert.True(api.ListCalls > listCalls);
        Assert.NotEqual("", model.Error);
    });

    [Fact]
    public Task Drag_move_is_optimistic_before_the_api_replies() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(1);
        var api = new Api();
        api.Tasks.Add(MakeTask("乐观改期", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;
        var gate = new TaskCompletionSource<OperationResult<TaskItemDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.PlannedDateGate = gate;

        var move = model.MoveTaskToDateAsync(id, target);

        // 回包前：行与日历已按目标日期展示，页面不进入忙碌态、不弹遮罩。
        Assert.Equal(target, model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        Assert.Contains("乐观改期", Assert.Single(model.Calendar.Days, day => day.Date == target).Tasks.Select(task => task.Title));
        Assert.False(model.IsBusy);
        var reply = api.Tasks[0] with { PlannedDateUtc = target, Revision = 2 };
        api.Tasks[0] = reply;
        gate.SetResult(OperationResult<TaskItemDto>.Success(reply));

        Assert.True(await move);
        Assert.Equal(2, model.Items.Single(item => item.Id == id).Revision);
    });

    [Fact]
    public Task Drag_move_to_the_same_date_is_a_no_op() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("同日不动", today));
        await using var model = Model(api);
        await model.InitializeAsync();

        var moved = await model.MoveTaskToDateAsync(api.Tasks[0].Id, today);

        Assert.True(moved);
        Assert.Empty(api.PlannedDates);
    });

    [Fact]
    public Task Dragging_onto_the_no_date_area_clears_the_planned_date() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var api = new Api();
        api.Tasks.Add(MakeTask("清空日期", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;

        var moved = await model.MoveTaskToDateAsync(id, null);

        Assert.True(moved);
        Assert.Equal((id, (DateOnly?)null, 1L), Assert.Single(api.PlannedDates));
        Assert.Null(model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        Assert.Equal(1, model.Calendar.NoDateCount);
    });

    [Fact]
    public Task Drag_data_round_trips_the_task_id_and_rejects_other_formats()
    {
        var row = new TaskListItemViewModel(MakeTask("拖拽数据", null), "无标题");
        var data = TaskCalendarDrag.CreateData(row);

        Assert.True(TaskCalendarDrag.TryReadTaskId(data, out var taskId));
        Assert.Equal(row.Id, taskId);
        Assert.False(TaskCalendarDrag.TryReadTaskId(new DataObject(), out _));
        var foreign = new DataObject();
        foreign.SetData(TaskAttachmentDrag.InternalFormatName, Guid.NewGuid().ToString());
        Assert.False(TaskCalendarDrag.TryReadTaskId(foreign, out _));
        return Task.CompletedTask;
    }

    [Fact]
    public Task Editor_saves_content_before_the_date_with_the_returned_revision() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(3);
        var api = new Api();
        api.Tasks.Add(MakeTask("原标题", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var id = api.Tasks[0].Id;

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.Title = "改标题并改期";
        model.Editor.PlannedDatePicker = target.ToDateTime(TimeOnly.MinValue);
        await model.SaveCommand.ExecuteAsync(null);

        // 内容更新先落库（Revision 1→2），日期提交带更新后的 Revision 2。
        Assert.Equal(1, Assert.Single(api.Updated).ExpectedRevision);
        Assert.Equal((id, (DateOnly?)target, 2L), Assert.Single(api.PlannedDates));
        Assert.Equal(target, model.Items.Single(item => item.Id == id).Item.PlannedDateUtc);
        // 编辑已内嵌在任务页：保存后保持编辑会话打开。
        Assert.True(model.IsEditorOpen);
    });

    [Fact]
    public Task Saved_feedback_survives_editor_reload_while_the_editor_stays_open() => Sta.Run(async () =>
    {
        // N63 回归：后台同步变更会再次调用
        // Editor.Load，而 Load 会无条件重发 PlannedDate 通知，旧实现据此清空了反馈。
        var api = new Api();
        api.Tasks.Add(MakeTask("保存反馈", null));
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.Title = "保存反馈（改）";
        await model.SaveCommand.ExecuteAsync(null);

        // 编辑器保持打开：保存反馈显示在编辑器内，列表反馈随编辑会话关闭后恢复。
        Assert.True(model.IsEditorOpen);
        Assert.True(model.HasMessage);
        Assert.False(model.ShowListMessage);

        model.Editor.Load(api.Tasks[0]);

        // 编辑器内的保存反馈不因后台重载被清空。
        Assert.True(model.HasMessage);
        Assert.False(model.ShowListMessage);
    });

    [Fact]
    public Task Editing_a_field_clears_the_old_feedback_while_the_editor_is_open() => Sta.Run(async () =>
    {
        var api = new Api();
        api.Tasks.Add(MakeTask("切换反馈", null));
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        await model.ToggleCommand.ExecuteAsync(null);
        Assert.True(model.IsEditorOpen);
        Assert.True(model.HasMessage);

        model.Editor.Title = "切换反馈（改）";

        // N63：编辑会话打开时用户改字段仍要立即清掉旧反馈。
        Assert.False(model.HasMessage);
    });

    [Fact]
    public Task Drag_date_with_dirty_editor_rebases_revision_and_keeps_input() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(3);
        var task = MakeTask("拖期编辑", today);
        var api = new Api();
        api.Tasks.Add(task);
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.Title = "拖期后保存";
        Assert.True(model.Editor.IsDirty);

        Assert.True(await model.MoveTaskToDateAsync(task.Id, target));

        // 改期已推进 Revision：编辑器跟随新日期与基线，但保留未保存的标题。
        Assert.Equal(2, api.Tasks[0].Revision);
        Assert.Equal(target, model.Editor.PlannedDate);
        Assert.Equal("拖期后保存", model.Editor.Title);
        Assert.True(model.Editor.IsDirty);

        await model.SaveCommand.ExecuteAsync(null);

        // 保存带的是改期后的 Revision，不应再撞冲突。
        var saved = Assert.Single(api.Tasks);
        Assert.Equal("拖期后保存", saved.Title);
        Assert.Equal(target, saved.PlannedDateUtc);
        Assert.Equal(3, saved.Revision);
        Assert.Equal("", model.Error);
        Assert.False(model.Editor.IsDirty);
    });

    [Fact]
    public Task List_toggle_with_dirty_editor_rebases_revision_before_save() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var task = MakeTask("切换后保存", today);
        var api = new Api();
        api.Tasks.Add(task);
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.Title = "切换后保存（改）";
        await model.ToggleCompletedCommand.ExecuteAsync(Assert.Single(model.Items));

        Assert.Equal(2, api.Tasks[0].Revision);
        Assert.True(model.Editor.Current!.IsCompleted);
        Assert.Equal("切换后保存（改）", model.Editor.Title);

        await model.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(api.Tasks);
        Assert.Equal("切换后保存（改）", saved.Title);
        Assert.True(saved.IsCompleted);
        Assert.Equal(3, saved.Revision);
        Assert.Equal("", model.Error);
    });

    [Fact]
    public Task Editor_pending_date_wins_over_drag_and_saves_last() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var dragged = today.AddDays(1);
        var picked = today.AddDays(5);
        var task = MakeTask("改期待保存", today);
        var api = new Api();
        api.Tasks.Add(task);
        await using var model = Model(api);
        await model.InitializeAsync();

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.PlannedDatePicker = picked.ToDateTime(TimeOnly.MinValue);

        Assert.True(await model.MoveTaskToDateAsync(task.Id, dragged));

        // 用户已改的日期不被拖放覆盖，但 Revision 仍跟随记录推进。
        Assert.Equal(dragged, api.Tasks[0].PlannedDateUtc);
        Assert.Equal(picked, model.Editor.PlannedDate);

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(picked, Assert.Single(api.Tasks).PlannedDateUtc);
        Assert.Equal("", model.Error);
    });

    [Fact]
    public Task Editor_date_conflict_keeps_the_dialog_open_and_reconciles_silently() => Sta.Run(async () =>
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = today.AddDays(2);
        var api = new Api();
        api.Tasks.Add(MakeTask("冲突编辑", today));
        await using var model = Model(api);
        await model.InitializeAsync();
        var listCalls = api.ListCalls;

        await model.SelectCommand.ExecuteAsync(api.Tasks[0]);
        model.Editor.Title = "改过标题";
        model.Editor.PlannedDatePicker = target.ToDateTime(TimeOnly.MinValue);
        api.PlannedDateResult = (_, _, _) =>
            OperationResult<TaskItemDto>.Failure(new OperationError(ErrorCodes.Conflict, "任务已被其他窗口修改", MessageKey: "Tasks.Error.Conflict"));
        await model.SaveCommand.ExecuteAsync(null);

        // 日期失败不清掉已落库的内容，弹窗保留并按服务端日期回填基线。
        Assert.True(model.IsEditorOpen);
        Assert.Equal("改过标题", Assert.Single(api.Updated).Title.Trim());
        Assert.Equal(today, model.Editor.PlannedDate);
        Assert.Equal("改过标题", model.Editor.Title);
        Assert.NotEqual("", model.Error);
        Assert.True(api.ListCalls > listCalls);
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
        internal List<(Guid Id, DateOnly? Date, long Revision)> PlannedDates { get; } = [];
        internal Func<Guid, DateOnly?, long, OperationResult<TaskItemDto>>? PlannedDateResult { get; set; }
        // 非空时改期请求挂起到测试显式放行，用于检查回包前的乐观状态。
        internal TaskCompletionSource<OperationResult<TaskItemDto>>? PlannedDateGate { get; set; }
        internal Exception? PlannedDateException { get; set; }
        internal int ListCalls { get; private set; }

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

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));
        }

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Updated.Add(request);
            var index = Tasks.FindIndex(task => task.Id == request.Id);
            if (request.ExpectedRevision != Tasks[index].Revision) return Task.FromResult(Conflict());
            var updated = Tasks[index] with { Title = request.Title.Trim(), Notes = request.Notes, Revision = request.ExpectedRevision + 1 };
            if (request.PlannedDateSpecified) updated = updated with { PlannedDateUtc = request.PlannedDateUtc };
            Tasks[index] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }

        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default)
        {
            var index = Tasks.FindIndex(task => task.Id == request.Id);
            if (request.ExpectedRevision != Tasks[index].Revision) return Task.FromResult(Conflict());
            var updated = Tasks[index] with { IsCompleted = request.IsCompleted, Revision = request.ExpectedRevision + 1 };
            Tasks[index] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }

        public Task<OperationResult<TaskItemDto>> SetPlannedDateAsync(Guid id, DateOnly? plannedDateUtc, long expectedRevision, CancellationToken cancellationToken = default)
        {
            PlannedDates.Add((id, plannedDateUtc, expectedRevision));
            if (PlannedDateException is { } exception) return Task.FromException<OperationResult<TaskItemDto>>(exception);
            if (PlannedDateGate is { } gate) return gate.Task;
            if (PlannedDateResult is { } handler) return Task.FromResult(handler(id, plannedDateUtc, expectedRevision));
            var index = Tasks.FindIndex(task => task.Id == id);
            if (expectedRevision != Tasks[index].Revision) return Task.FromResult(Conflict());
            var updated = Tasks[index] with { PlannedDateUtc = plannedDateUtc, Revision = expectedRevision + 1 };
            Tasks[index] = updated;
            return Task.FromResult(OperationResult<TaskItemDto>.Success(updated));
        }

        private static OperationResult<TaskItemDto> Conflict() =>
            OperationResult<TaskItemDto>.Failure(new OperationError(ErrorCodes.Conflict, "任务已被其他窗口修改", MessageKey: "Tasks.Error.Conflict"));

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
