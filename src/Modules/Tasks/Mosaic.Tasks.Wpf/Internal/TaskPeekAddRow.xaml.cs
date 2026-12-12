using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Mosaic.Tasks.Wpf.Internal;

/// <summary>
/// Inline quick-add row hosted by the task peek list page. It only enters the visual tree while
/// expanded so the read-only list keeps exposing no editors.
/// </summary>
internal partial class TaskPeekAddRow : UserControl
{
    internal Func<string, Task>? SubmitRequested;
    internal Action? Cancelled;
    private bool _busy;

    internal TaskPeekAddRow()
    {
        InitializeComponent();
        ApplyLabels();
        RefreshInput();
    }

    internal void FocusInput()
    {
        AddTitle.Focus();
        if (!AddTitle.IsKeyboardFocused) Keyboard.Focus(AddTitle);
    }

    internal void Reset() => AddTitle.Clear();

    internal void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshInput();
        ApplyLabels();
    }

    internal void ApplyLabels()
    {
        AutomationProperties.SetName(AddTitle, TaskLocalization.Localize("Tasks.Peek.AddPlaceholder", "新任务标题"));
        AddPlaceholder.Text = TaskLocalization.Localize("Tasks.Peek.AddPlaceholder", "新任务标题");
        var submit = _busy ? TaskLocalization.Localize("Tasks.Peek.AddBusy", "正在添加任务…")
            : TaskLocalization.Localize("Tasks.Peek.AddSubmit", "添加");
        AddSubmit.Content = _busy ? "…" : TaskLocalization.Localize("Tasks.Peek.AddSubmit", "添加");
        AddSubmit.ToolTip = submit;
        AutomationProperties.SetName(AddSubmit, submit);
        var cancel = TaskLocalization.Localize("Tasks.Peek.AddCancel", "取消");
        AddCancel.Content = cancel;
        AddCancel.ToolTip = cancel;
        AutomationProperties.SetName(AddCancel, cancel);
    }

    private void RefreshInput()
    {
        AddPlaceholder.Visibility = string.IsNullOrEmpty(AddTitle.Text) ? Visibility.Visible : Visibility.Collapsed;
        AddTitle.IsEnabled = !_busy;
        AddCancel.IsEnabled = !_busy;
        AddSubmit.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(AddTitle.Text);
    }

    private void AddTitleChanged(object sender, TextChangedEventArgs e) => RefreshInput();

    private void AddTitleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SubmitAdd(sender, e); return; }
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Cancelled?.Invoke();
    }

    private async void SubmitAdd(object sender, RoutedEventArgs e)
    {
        if (e is KeyEventArgs key) { if (key.Key != Key.Enter) return; e.Handled = true; }
        else e.Handled = true;
        if (_busy || string.IsNullOrWhiteSpace(AddTitle.Text) || SubmitRequested is not { } request) return;
        await request(AddTitle.Text);
    }

    private void CancelAddClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Cancelled?.Invoke();
    }
}
