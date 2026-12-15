using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Mosaic.Presentation.Wpf;
using Mosaic.Tasks.Wpf.Internal;

namespace Mosaic.Tasks.Wpf.Views;

// N59：新建/编辑任务从 TasksView 右侧常驻面板改为独立弹窗。
// 弹窗复用同一个 TasksViewModel 与 TaskEditorView，保存/归档/删除等把
// IsEditorOpen 置 false 的动作完成后自动关闭；用户关闭时走 BackToListAsync 的未保存三键确认。
internal sealed partial class TaskEditorWindow : Window
{
    private readonly TasksViewModel _model;
    private bool _allowClose;

    internal TaskEditorWindow(TasksViewModel model)
    {
        _model = model;
        InitializeComponent();
        DataContext = model;
        Width = Math.Clamp(model.EditorPaneWidth, 420, 760);
        model.PropertyChanged += OnModelPropertyChanged;
        model.Editor.PropertyChanged += OnEditorPropertyChanged;
        Closing += OnClosing;
        Closed += OnClosed;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        UpdateEditorTitle();
    }

    internal void UpdateEditorTitle()
    {
        var editing = _model.Editor.HasTask;
        Title = WindowTitleText.Text = TaskLocalization.Localize(
            editing ? "Tasks.Window.Title.Edit" : "Tasks.Window.Title.New",
            editing ? "编辑任务" : "新建任务");
    }

    // 已进入关闭收尾或已经不可见：视图不该再复用它，应新建窗口。
    internal bool IsClosingOrClosed => _allowClose || !IsVisible;

    // 页面卸载或宿主显式收尾时使用：离开守卫已经执行过，不再重复询问。
    internal void CloseWithoutPrompt()
    {
        _allowClose = true;
        if (IsVisible) Close();
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e) => Close();

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_model.BackToListCommand.CanExecute(null))
            await _model.BackToListCommand.ExecuteAsync(null);
        if (_model.IsEditorOpen) return;
        // 不能在本轮 Closing 里直接 Close（WPF 会抛“窗口关闭期间无法调用 Close”）；
        // 延后一次由调度器再关。
        _allowClose = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsVisible) Close();
        }));
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TasksViewModel.IsEditorOpen)) return;
        if (_model.IsEditorOpen)
        {
            UpdateEditorTitle();
            return;
        }
        // 保存成功后 IsEditorOpen 置 false。延后到 Background（低于常规 async 续延的
        // Normal 优先级）再关闭，让“保存后立刻切换任务/再次打开”的同轮流程复用窗口，
        // 避免弹窗先关再开的闪烁。
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_model.IsEditorOpen) return;
            _allowClose = true;
            if (IsVisible) Close();
        }));
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskEditorViewModel.HasTask)) UpdateEditorTitle();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // LanguageChanged 是静态事件，可能由其他线程触发；只在窗口可见期间订阅，
        // 并统一回到窗口调度器更新标题，避免跨线程访问已关闭的窗口。
        if (Dispatcher.CheckAccess()) UpdateEditorTitle();
        else Dispatcher.BeginInvoke(new Action(UpdateEditorTitle));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MosaicLocalizationManager.LanguageChanged -= OnLanguageChanged;
        MosaicLocalizationManager.LanguageChanged += OnLanguageChanged;
        UpdateEditorTitle();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        MosaicLocalizationManager.LanguageChanged -= OnLanguageChanged;

    private void OnClosed(object? sender, EventArgs e)
    {
        _model.PropertyChanged -= OnModelPropertyChanged;
        _model.Editor.PropertyChanged -= OnEditorPropertyChanged;
        MosaicLocalizationManager.LanguageChanged -= OnLanguageChanged;
        Closing -= OnClosing;
        Closed -= OnClosed;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
    }
}
