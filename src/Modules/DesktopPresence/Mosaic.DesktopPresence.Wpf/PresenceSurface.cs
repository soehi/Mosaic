using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Mosaic.Contracts;
using Mosaic.DesktopPresence.Contracts;
using Mosaic.DesktopPresence.Core;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;

namespace Mosaic.DesktopPresence.Wpf;

internal sealed class PresenceSurface(IDesktopWindowHost host, ICompanionViewFactory factory,
    ISettingsCore settings, IDiagnosticSink diagnostics) : IDesktopPresenceSurface
{
    private string? _lastFilter;
    private Task _preferenceSave = Task.CompletedTask;
    private Window? _edge;
    private Window? _popup;
    private ICompanionViewSession? _session;
    private CancellationTokenSource? _sessionCancellation;
    private readonly DispatcherTimer _hover = new();
    private readonly DispatcherTimer _dismiss = new();
    private readonly DispatcherTimer _pointer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private bool _lastPressed;
    private bool _stopped;
    private bool _closingWindows;
    private bool _observing;
    private int _sessionGeneration;
    // 承载视图的自然高度只在它自己报告布局失效后才变；同一版本与宽度下重复调用 PositionWindows
    // （鼠标轮询、DPI 通知、显示器变化）不必再次做无约束 measure。
    private int _measureVersion;
    private int _measuredVersion = -1;
    private double _measuredWidth = double.NaN;
    private double _measuredHeight;
    private DispatcherOperation? _measureOperation;
    private ContextMenu? _edgeMenu;
    private EventHandler? _sessionLayoutHandler;
    private bool _toolTipActive,_contentMenuActive;
    // 旧会话的关闭与释放可能要等待在途查询，不能挡住下一次点击；所有清理串成一条可跟踪的链，
    // 停止时统一等待，避免后台任务在窗口释放之后继续访问旧会话。
    private Task _sessionCleanup = Task.CompletedTask;
    private IReadOnlyDictionary<string, object?> _values = new Dictionary<string, object?>();
    internal IDesktopPresenceApi? Api { get; set; }
    private string Text(string key) => MosaicLocalizationManager.TryFindResource(key) ?? key;
    private string Read(string id, string fallback) => PresenceSettings.ReadString(_values, id, fallback);
    private int Read(string id, int fallback) => PresenceSettings.ReadInt(_values, id, fallback);
    private bool Read(string id, bool fallback) => PresenceSettings.ReadBool(_values, id, fallback);
    private Rect Area => PresenceScreen.WorkArea(host.MainWindowHandle, Read("desktop.edge.monitor", "Primary") == "LastMainWindow");
    // 分层窗口的几何只在真正变化时写入：重复写同一位置会让 WPF 每帧重建合成表面。
    private static bool Near(double current, double target) => !double.IsNaN(current) && Math.Abs(current - target) < 0.5;
    internal double MaximumOffset(IReadOnlyDictionary<string, object?> values)
    {
        var area = PresenceScreen.WorkArea(host.MainWindowHandle, PresenceSettings.ReadString(values, "desktop.edge.monitor", "Primary") == "LastMainWindow");
        var side = PresenceSettings.ReadString(values, "desktop.edge.anchor", "RightEdgeTop") == "RightEdgeTop" ? area.Height : area.Width;
        return Math.Max(0, side - PresenceSettings.ReadInt(values, "desktop.edge.tabSize", 32));
    }

    // 这些定义会改变弹窗外框或承载视图的结构，必须重建 ICompanionViewSession。
    private static readonly string[] PopupSessionSettingIds =
    [
        "desktop.popup.filter", "desktop.popup.filterSwitch", "desktop.popup.maxItems",
        "desktop.popup.openColor", "desktop.popup.completedColor", "desktop.popup.rowGap",
        "desktop.popup.rowPaddingY", "desktop.popup.titleFontSize", "desktop.popup.titleMaxLines",
        "desktop.popup.completionToggle", "desktop.popup.padding", "desktop.popup.cornerRadius",
        "desktop.popup.showHints"
    ];

    // 这些定义只影响窗口位置与尺寸，重新测量即可，无需重建会话。
    private static readonly string[] LayoutSettingIds =
    [
        "desktop.edge.monitor", "desktop.edge.anchor", "desktop.edge.tabSize",
        "desktop.edge.visibleDepth", "desktop.edge.offset", "desktop.edge.topmost",
        "desktop.popup.width", "desktop.popup.maxHeight", "desktop.popup.fitContent"
    ];

    internal async Task UpdateSettingsAsync(IReadOnlyDictionary<string, object?> values)
    {
        var previous = _values;
        _values = new Dictionary<string, object?>(values);
        // 只接受有效筛选值；"Unset" 表示尚无最近选择，此时回退到默认筛选。
        var lastFilter = Read("desktop.popup.lastFilter", "Unset");
        _lastFilter = IsFilter(lastFilter) ? lastFilter : null;
        _hover.Stop(); _dismiss.Stop();
        var first = previous.Count == 0;
        if (first || LayoutSettingIds.Any(id => !Equals(previous.GetValueOrDefault(id), values.GetValueOrDefault(id))))
            PositionWindows();
        if (Api is { } api && (first || PopupSessionSettingIds.Any(id =>
                !Equals(previous.GetValueOrDefault(id), values.GetValueOrDefault(id)))))
        {
            // 刷新弹窗需要经过 PresenceController 的请求队列；队列繁忙时设置应用只做有界等待。
            try { ReportResult(await api.RequestRefreshAsync().WaitAsync(TimeSpan.FromSeconds(1))); }
            catch (Exception exception) { Report(exception); }
        }
    }

    private static bool IsFilter(string? filter) => filter is "All" or "Open" or "Completed";

    private async void SessionFilterChanged(object? sender, string filter)
    {
        if (!ReferenceEquals(sender, _session) || !IsFilter(filter) || _stopped) return;
        _lastFilter = filter;
        var previous = _preferenceSave;
        _preferenceSave = SaveFilterAsync(previous, filter);
        try { await _preferenceSave; }
        catch (Exception exception) { Report(exception); }
    }

    // 只订阅一次：实现了显式可选接口的会话走可选接口，其余实现回退到基础接口的默认事件。
    private void AttachFilterChanged(ICompanionViewSession session, bool subscribe)
    {
        if (session is ICompanionFilterSelection selection)
        {
            if (subscribe) selection.FilterChanged += SessionFilterChanged;
            else selection.FilterChanged -= SessionFilterChanged;
            return;
        }
        if (subscribe) session.FilterChanged += SessionFilterChanged;
        else session.FilterChanged -= SessionFilterChanged;
    }

    private async Task SaveFilterAsync(Task previous, string filter)
    {
        try { await previous.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        var result = await settings.SaveModulePreferenceAsync(
            "desktop-presence", "desktop.popup.lastFilter", filter).WaitAsync(TimeSpan.FromSeconds(10));
        if (!result.IsSuccess)
            throw new InvalidOperationException($"desktop.presence.filter.save: {result.Error!.Message}");
    }

    public Task ShowEdgeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_stopped) throw new ObjectDisposedException(nameof(PresenceSurface));
        if (_edge is null)
        {
            _edge = CreateWindow("Presence.Edge", "PresenceEdge");
            var mark = new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Focusable = true };
            mark.SetResourceReference(Border.BackgroundProperty, MosaicTheme.AccentButtonBackgroundBrushKey);
            mark.SetResourceReference(Border.BorderBrushProperty, MosaicTheme.FocusBrushKey);
            var line = new Border { Width = 3, Height = 14, Margin = new Thickness(4, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(1.5) };
            line.SetResourceReference(Border.BackgroundProperty, MosaicTheme.AccentButtonTextBrushKey);
            mark.Child = line;
            var trigger = new Button { Content = mark, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                MinWidth = 0, MinHeight = 0, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch, ClipToBounds = true };
            trigger.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, "Presence.Edge");
            System.Windows.Automation.AutomationProperties.SetAutomationId(trigger, "PresenceTrigger");
            trigger.Click += async (_, _) => await PopupAsync();
            _edge.Content = trigger;
            var menu = new ContextMenu();
            _edgeMenu = menu;
            menu.Opened += (_, _) => _dismiss.Stop();
            menu.Closed += (_, _) => ScheduleDismiss();
            menu.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; menu.IsOpen = false; trigger.Focus(); } };
            var restore = new MenuItem(); restore.SetResourceReference(HeaderedItemsControl.HeaderProperty, "Presence.Restore");
            restore.Click += async (_, _) => await RestoreAsync();
            var exit = new MenuItem(); exit.SetResourceReference(HeaderedItemsControl.HeaderProperty, "Presence.Exit");
            exit.Click += async (_, _) => await ExitAsync();
            menu.Items.Add(restore); menu.Items.Add(exit); trigger.ContextMenu = menu;
            _edge.MouseEnter += (_, _) =>
            {
                _dismiss.Stop();
                if (Read("desktop.edge.activation", "SingleClick") == "Hover")
                {
                    _hover.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Read("desktop.edge.hoverDelayMilliseconds", 300)));
                    _hover.Start();
                }
            };
            _edge.MouseLeave += (_, _) => { _hover.Stop(); ScheduleDismiss(); };
            _edge.PreviewMouseLeftButtonDown += async (_, e) =>
            {
                if (PresenceActivationRules.Matches(Activation, e.ClickCount)) await PopupAsync();
                e.Handled = true;
            };
            _edge.PreviewKeyDown += async (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space) { e.Handled = true; await PopupAsync(); }
                else if (e.Key == Key.Escape) { e.Handled = true; await DismissAsync(); }
            };
            _edge.Closing += async (_, e) => { if (_closingWindows) return; e.Cancel = true; await RestoreAsync(); };
            _hover.Tick += HoverElapsed;
            _dismiss.Tick += DismissElapsed;
            _pointer.Tick += PointerTick;
        }
        if (!_observing)
        {
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemParameters.StaticPropertyChanged += WorkAreaChanged;
            MosaicThemeManager.ThemeChanged += DisplayChanged;
            MosaicLocalizationManager.LanguageChanged += DisplayChanged;
            _observing = true;
        }
        PositionWindows();
        _edge.Show();
        PositionWindows();
        return Task.CompletedTask;
    }

    private EdgeActivationMode Activation => Enum.TryParse<EdgeActivationMode>(Read("desktop.edge.activation", "SingleClick"), out var mode) ? mode : EdgeActivationMode.SingleClick;
    private async void HoverElapsed(object? sender, EventArgs e)
    {
        _hover.Stop();
        // The controller already gates popup opening by showTiming (MainVisible is allowed while
        // the timing keeps the entry visible, e.g. Always/Minimized); resident-parked idling keeps
        // its previous behavior. PopupOpen/PopupError are excluded so hovering never closes it.
        if (_edge?.IsMouseOver == true && PresenceActivationRules.Matches(Activation, 0, true) &&
            Api?.State is DesktopPresenceState.MainVisible or DesktopPresenceState.ResidentIdle) await PopupAsync();
    }
    private async void DismissElapsed(object? sender, EventArgs e)
    {
        _dismiss.Stop();
        if (!Inside()) await DismissAsync();
    }
    private bool Inside(bool includeFocus = true) => _contentMenuActive || (_session is ICompanionInteraction {IsInteracting:true}) || (includeFocus && _popup?.IsKeyboardFocusWithin == true) || _toolTipActive || _edgeMenu?.IsOpen == true ||
        (_popup?.Content is PresencePopupView view && view.IsFloatingInteractionActive) ||
        (_edge is not null && PresenceScreen.PointerInside(_edge)) || (_popup is not null && PresenceScreen.PointerInside(_popup));
    private void ScheduleDismiss()
    {
        if (_popup is null || !Read("desktop.popup.autoHide", true) || Inside()) return;
        _dismiss.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Read("desktop.popup.dismissDelayMilliseconds", 250)));
        _dismiss.Start();
    }
    private async void PointerTick(object? sender, EventArgs e)
    {
        if (_popup is null) return;
        var pressed = PresenceScreen.LeftPressed;
        var outside = !Inside();
        if (pressed && !_lastPressed && !Inside(includeFocus: false)) await DismissAsync();
        _lastPressed = pressed;
        if (!outside) _dismiss.Stop();
        else if (!_dismiss.IsEnabled) ScheduleDismiss();
    }

    public Task ShowPopupAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_popup is not null || _stopped) return Task.CompletedTask;
        _sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var showFilterSwitch = Read("desktop.popup.filterSwitch", true);
        var defaultFilter = Read("desktop.popup.filter", "All");
        var filter = showFilterSwitch ? _lastFilter ?? defaultFilter : defaultFilter;
        _session = factory.Create(new(filter, Read("desktop.popup.maxItems", 12),
            Read("desktop.popup.openColor", "Theme"), Read("desktop.popup.completedColor", "Theme"),
            Read("desktop.popup.rowGap", 0), Read("desktop.popup.rowPaddingY", 12),
            Read("desktop.popup.titleFontSize", 14), Read("desktop.popup.titleMaxLines", 2),
            Read("desktop.popup.completionToggle", true), showFilterSwitch));
        var generation = ++_sessionGeneration;
        // 新会话意味着新的承载视图：上一次会话缓存下来的自然高度不能再用。
        ++_measureVersion; _measuredVersion = -1; _measuredWidth = double.NaN;
        _sessionLayoutHandler = (_, _) => QueueMeasure(generation);
        _session.LayoutInvalidated += _sessionLayoutHandler;
        _session.DismissRequested += SessionDismissRequested;
        if (showFilterSwitch) AttachFilterChanged(_session, subscribe: true);
        _popup = CreateWindow("Presence.Title", "PresencePopup");
        var popupView = new PresencePopupView(_session.View, RestoreAsync, ExitAsync, DismissAsync,
            Read("desktop.popup.autoHide", true), Read("desktop.popup.padding", 16), Read("desktop.popup.cornerRadius", 12),
            Read("desktop.popup.showHints", false), Math.Min(Read("desktop.popup.maxHeight", 560), Area.Height) < 360);
        popupView.InteractionChanged += (_, _) => { if (Inside()) _dismiss.Stop(); else ScheduleDismiss(); };
        _popup.Content = popupView;
        _popup.AddHandler(ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler((_, _) => { _toolTipActive = true; _dismiss.Stop(); }));
        _popup.AddHandler(ToolTipService.ToolTipClosingEvent, new ToolTipEventHandler((_, _) => { _toolTipActive = false; ScheduleDismiss(); }));
        _popup.AddHandler(ContextMenuService.ContextMenuOpeningEvent,new ContextMenuEventHandler((_,_)=>{_contentMenuActive=true;_dismiss.Stop();}));
        _popup.AddHandler(ContextMenuService.ContextMenuClosingEvent,new ContextMenuEventHandler((_,_)=>{_contentMenuActive=false;ScheduleDismiss();}));
        _popup.MouseEnter += (_, _) => _dismiss.Stop();
        _popup.MouseLeave += (_, _) => ScheduleDismiss();
        _popup.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!popupView.CloseMenuForEscape() && !(_session is ICompanionInteraction interaction && interaction.CancelInteraction()) && !(_session is ICompanionNavigation navigation && navigation.TryGoBack()))
                    await DismissAsync();
            }
        };
        _popup.Closing += async (_, e) => { if (_closingWindows) return; e.Cancel = true; await DismissAsync(); };
        PositionWindows(); _popup.Show(); PositionWindows();
        _lastPressed = PresenceScreen.LeftPressed; _pointer.Start();
        _ = InitializeSessionAsync(_session, _sessionCancellation.Token, generation);
        return Task.CompletedTask;
    }

    private async void SessionDismissRequested(object? sender, EventArgs e)
    {
        if (_popup is not null && ReferenceEquals(sender, _session) && Read("desktop.popup.autoHide", true))
            await DismissAsync();
    }

    private async Task InitializeSessionAsync(ICompanionViewSession session, CancellationToken token, int generation)
    {
        try { await session.InitializeAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { Report(exception); }
        finally { QueueMeasure(generation); }
    }

    private void QueueMeasure(int generation)
    {
        var popup = _popup;
        if (popup is null || _stopped || generation != _sessionGeneration) return;
        if (!popup.Dispatcher.CheckAccess()) { popup.Dispatcher.BeginInvoke(new Action(() => QueueMeasure(generation))); return; }
        // 承载视图报告了布局失效：自然高度可能已变，下一次 PositionWindows 需要重新测量。
        ++_measureVersion;
        if (_measureOperation?.Status == DispatcherOperationStatus.Pending) return;
        _measureOperation = popup.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _measureOperation = null;
            if (!_stopped && generation == _sessionGeneration && ReferenceEquals(popup, _popup)) PositionWindows();
        }));
    }

    public Task ClosePopupAsync()
    {
        _hover.Stop(); _dismiss.Stop(); _pointer.Stop();
        ++_sessionGeneration;
        _toolTipActive = false; _contentMenuActive=false;
        _measureOperation?.Abort(); _measureOperation = null;
        var popup = _popup; _popup = null;
        var session = _session; _session = null;
        if (session is not null)
        {
            if (_sessionLayoutHandler is not null) session.LayoutInvalidated -= _sessionLayoutHandler;
            session.DismissRequested -= SessionDismissRequested;
            AttachFilterChanged(session, subscribe: false);
        }
        _sessionLayoutHandler = null;
        var cancellation = _sessionCancellation; _sessionCancellation = null;
        // 取消令牌必须同步生效，才能让在途查询立刻结束；之后的关闭与释放只等待这一次会话。
        cancellation?.Cancel();
        if (popup is not null)
        {
            if (popup.Content is PresencePopupView popupView) popupView.CloseFloatingContent();
            _closingWindows = true;
            try { popup.Close(); } finally { _closingWindows = false; }
            popup.Content = null;
        }
        // 会话清理可能最多等待两个 2 秒窗口（在途查询与归档写回），绝不能留在请求串行化内部
        // 同步等待，否则下一次点击会被排队。清理只持有本次摘除的局部引用，不触碰新的弹窗或会话字段。
        if (session is not null)
            _sessionCleanup = CleanupSessionAsync(_sessionCleanup, session, cancellation);
        else cancellation?.Dispose();
        return Task.CompletedTask;
    }

    private async Task CleanupSessionAsync(Task previous, ICompanionViewSession session, CancellationTokenSource? cancellation)
    {
        try { await previous; }
        catch (Exception exception) { Report(exception); }
        try
        {
            try { await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception exception) { Report(exception); }
            finally { await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)); }
        }
        catch (Exception exception) { Report(exception); }
        finally { cancellation?.Dispose(); }
    }

    public Task HideEdgeAsync()
    {
        _hover.Stop(); _dismiss.Stop();
        _edge?.Hide();
        return Task.CompletedTask;
    }

    // Idempotent edge visibility used by show-timing transitions. Unlike the parking path this must
    // also be able to create the window: showTiming=Always asks for the entry on first launch and
    // right after the setting changes, before the main window has ever been parked. Visibility
    // requests therefore share ShowEdgeAsync's construction path, and repeated calls stay idempotent.
    public Task SetEdgeVisibleAsync(bool visible) =>
        visible ? ShowEdgeAsync(CancellationToken.None) : HideEdgeAsync();

    public async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;
        Exception? closeFailure = null;
        try { await ClosePopupAsync(); } catch (Exception exception) { closeFailure = exception; }
        // 后台清理必须在释放窗口与计时器之前收敛：每个清理任务最多等待两个 2 秒窗口，
        // 停止阶段没有新的点击，等待是安全的；异常已在清理链内部上报，这里只兜底。
        try { await _sessionCleanup.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) { Report(exception); }
        _sessionCleanup = Task.CompletedTask;
        // 停止阶段只在有界窗口内等待在途偏好写入：即使写入仍卡在设置管线里，
        // 也不能让模块停止与 PresenceController 的请求队列无限期互相等待。
        try { await _preferenceSave.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception exception) { Report(exception); }
        _preferenceSave = Task.CompletedTask;
        _hover.Stop(); _dismiss.Stop(); _pointer.Stop();
        _hover.Tick -= HoverElapsed; _dismiss.Tick -= DismissElapsed; _pointer.Tick -= PointerTick;
        if (_observing)
        {
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemParameters.StaticPropertyChanged -= WorkAreaChanged;
            MosaicThemeManager.ThemeChanged -= DisplayChanged;
            MosaicLocalizationManager.LanguageChanged -= DisplayChanged;
            _observing = false;
        }
        _closingWindows = true;
        try { if (_edgeMenu is not null) _edgeMenu.IsOpen = false; _edgeMenu = null; _edge?.Close(); _edge = null; } finally { _closingWindows = false; }
        if (closeFailure is not null) throw closeFailure;
    }

    private Window CreateWindow(string titleKey, string automationId)
    {
        var window = new Window { Title = Text(titleKey), WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false, ShowActivated = false, FontSize = 14, UseLayoutRounding = true };
        window.SetResourceReference(Control.ForegroundProperty, MosaicTheme.TextPrimaryBrushKey);
        window.SetResourceReference(FrameworkElement.ToolTipProperty, titleKey);
        // 跨屏移动会换显示器，缓存的屏幕几何与自然高度随之失效。
        window.DpiChanged += (_, _) => { PresenceScreen.Reset(); ++_measureVersion; window.Dispatcher.BeginInvoke(PositionWindows); };
        System.Windows.Automation.AutomationProperties.SetAutomationId(window, automationId);
        window.SetResourceReference(System.Windows.Automation.AutomationProperties.NameProperty, titleKey);
        return window;
    }

    private void PositionWindows()
    {
        if (_stopped) return;
        var area = Area;
        var size = Read("desktop.edge.tabSize", 32);
        var depth = Math.Min(size, Read("desktop.edge.visibleDepth", 12));
        var rightEdge = Read("desktop.edge.anchor", "RightEdgeTop") == "RightEdgeTop";
        var offset = Math.Clamp(Read("desktop.edge.offset", 24), 0, Math.Max(0, (rightEdge ? area.Height : area.Width) - size));
        var lastWindow = Read("desktop.edge.monitor", "Primary") == "LastMainWindow";
        if (_edge is not null)
        {
            Set(_edge, size, size,
                rightEdge ? area.Right - depth : area.Right - offset - size,
                rightEdge ? area.Top + offset : area.Top - size + depth);
            if (_edge.Topmost != Read("desktop.edge.topmost", true)) _edge.Topmost = Read("desktop.edge.topmost", true);
            PresenceScreen.Place(_edge, host.MainWindowHandle, lastWindow);
        }
        if (_popup is not null)
        {
            var width = Math.Max(1, Math.Min(Read("desktop.popup.width", 380), area.Width));
            var maximumHeight = Math.Max(1, Math.Min(Read("desktop.popup.maxHeight", 560), area.Height));
            var height = maximumHeight;
            if (Read("desktop.popup.fitContent", true) && _popup.Content is FrameworkElement content)
            {
                // Only the companion's own list scrolls. An unconstrained measure gives
                // the generic container's natural height without inspecting its content.
                // 无约束 measure 会遍历整棵视觉树，只在视图报告布局失效或宽度变化后重做。
                if (_measuredVersion != _measureVersion || !Near(_measuredWidth, width))
                {
                    content.Measure(new Size(width, double.PositiveInfinity));
                    _measuredHeight = content.DesiredSize.Height;
                    _measuredVersion = _measureVersion;
                    _measuredWidth = width;
                }
                height = Math.Max(1, Math.Min(maximumHeight, Math.Ceiling(_measuredHeight)));
            }
            var left = rightEdge ? Math.Max(area.Left, area.Right - depth - width) : Math.Clamp(area.Right - offset - width, area.Left, area.Right - width);
            var top = rightEdge ? Math.Clamp(area.Top + offset, area.Top, area.Bottom - height) : area.Top + depth;
            if (top + height > area.Bottom) top = area.Bottom - height;
            Set(_popup, width, height, left, top);
            if (_popup.Topmost != Read("desktop.edge.topmost", true)) _popup.Topmost = Read("desktop.edge.topmost", true);
            PresenceScreen.Place(_popup, host.MainWindowHandle, lastWindow);
        }
    }

    /// <summary>Writes a window's geometry only where it changes; identical writes rebuild the layered surface.</summary>
    private static void Set(Window window, double width, double height, double left, double top)
    {
        if (!Near(window.Width, width)) window.Width = width;
        if (!Near(window.Height, height)) window.Height = height;
        if (!Near(window.Left, left)) window.Left = left;
        if (!Near(window.Top, top)) window.Top = top;
    }

    private void DisplayChanged(object? sender, EventArgs e)
    {
        // 显示器配置、DPI 或工作区变了：缓存的屏幕几何与承载视图的自然高度都可能失效。
        PresenceScreen.Reset();
        ++_measureVersion;
        var dispatcher = _popup?.Dispatcher ?? _edge?.Dispatcher ?? Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(PositionWindows);
    }
    private void WorkAreaChanged(object? sender, PropertyChangedEventArgs e) => DisplayChanged(sender, e);
    private async Task PopupAsync() { if (Api is { } api) ShowResult(await api.RequestPopupAsync()); }
    private async Task RestoreAsync() { if (Api is { } api) ShowResult(await api.RequestRestoreAsync()); }
    private async Task DismissAsync() { if (Api is { } api) ShowResult(await api.RequestDismissAsync()); }
    private async Task ExitAsync()
    {
        if (Api is { } api && await api.RequestExitAsync() == ExitRequestResult.Failed)
            MessageBox.Show(Text("Presence.Failed"), Text("Presence.Title"));
    }
    private void ShowResult(OperationResult result) { if (!result.IsSuccess && Api?.State != DesktopPresenceState.Exiting) MessageBox.Show(result.Error!.Message, Text("Presence.Title")); }
    // 设置应用期间的刷新失败不能弹窗阻塞设置操作（ApplyAsync 正在 Settings 的操作锁内），只上报诊断。
    private void ReportResult(OperationResult result)
    {
        if (result.IsSuccess) return;
        diagnostics.Report(Guid.NewGuid().ToString("N"),
            new InvalidOperationException($"desktop.presence.refresh: {result.Error!.Message}"));
    }
    private void Report(Exception exception) => diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
}
