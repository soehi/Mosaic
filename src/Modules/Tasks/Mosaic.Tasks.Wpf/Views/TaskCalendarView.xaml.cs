using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Tasks.Wpf.Views;

public partial class TaskCalendarView : UserControl
{
    private Point? _dragStart;
    private TaskListItemViewModel? _dragCandidate;
    private bool _dragFinished;

    public TaskCalendarView() => InitializeComponent();

    // 越过系统拖拽阈值才启动 DoDragDrop；否则保留按钮原有点击（打开编辑器）。
    private void OnCalendarTaskPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragFinished = false;
        if (e.ChangedButton != MouseButton.Left || sender is not FrameworkElement { DataContext: TaskListItemViewModel item })
        {
            _dragCandidate = null;
            _dragStart = null;
            return;
        }
        _dragStart = e.GetPosition(null);
        _dragCandidate = item;
    }

    private void OnCalendarTaskPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is not { } item || _dragStart is not { } start) return;
        var current = e.GetPosition(null);
        if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragCandidate = null;
        _dragStart = null;
        _dragFinished = true;
        // DoDragDrop 同步阻塞到放置或取消，期间鼠标一直处于按下状态。
        TaskCalendarDrag.Run((DependencyObject)sender, TaskCalendarDrag.CreateData(item));
    }

    private void OnCalendarTaskPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var finished = _dragFinished;
        _dragFinished = false;
        _dragCandidate = null;
        _dragStart = null;
        // 拖拽结束的抬键不能再触发 Button.Click，否则每次改期都会顺带打开编辑弹窗。
        if (finished) e.Handled = true;
    }

    private void OnDayDragOver(object sender, DragEventArgs e) => ApplyDropEffects(e);

    private void OnDayDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not TasksViewModel model) return;
        if (sender is not FrameworkElement { Tag: DateOnly date }) return;
        if (!TaskCalendarDrag.TryReadTaskId(e.Data, out var taskId)) return;
        model.Calendar.MoveTaskCommand.Execute(new CalendarTaskMoveRequest(taskId, date));
    }

    private void OnNoDateDragOver(object sender, DragEventArgs e) => ApplyDropEffects(e);

    private void OnNoDateDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not TasksViewModel model) return;
        if (!TaskCalendarDrag.TryReadTaskId(e.Data, out var taskId)) return;
        // 拖进「无日期」区等同于清除计划日期。
        model.Calendar.MoveTaskCommand.Execute(new CalendarTaskMoveRequest(taskId, null));
    }

    // 只接受本页任务拖拽格式；其他格式（如附件导出）显示禁止放置，避免光标误导。
    private static void ApplyDropEffects(DragEventArgs e)
    {
        e.Effects = TaskCalendarDrag.TryReadTaskId(e.Data, out _) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }
}
