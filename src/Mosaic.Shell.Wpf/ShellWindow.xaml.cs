using System.Windows;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;

namespace Mosaic.Shell.Wpf;

public partial class ShellWindow : Window, IAsyncDisposable
{
    private readonly ShellViewModel _model;
    private Thickness _pageMargin = new(32, 30, 28, 28);

    public ShellWindow(ContributionRegistry contributions, IUserDialogService dialogs, Mosaic.Settings.Contracts.ISettingsApi? settings = null, SettingsPageRegistry? settingsPages = null)
    {
        InitializeComponent();
        Title = MosaicVersion.WindowTitle;
        VersionText.Text = MosaicVersion.Display;
        VersionText.ToolTip = MosaicVersion.Display;
        _model = new(contributions, dialogs, settings); DataContext = _model;
        MosaicWindowChrome.Attach(this);
        ShellSettingsApplier.Attach(this);
        Closed += (_, _) => ShellSettingsApplier.Detach(this);
    }

    public async Task InitializeAsync()
    {
        await _model.InitializeAsync();
        if (_model.InitialValues is { } values) ApplyWindowMetrics(values);
    }
    public Task<bool> CanCloseAsync() => _model.CanCloseAsync();
    public async ValueTask DisposeAsync() => await _model.DisposeAsync();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ClampToVirtualScreen();
        ApplyPageLayout();
    }

    /// <summary>
    /// 保存的窗口位置可能来自副显示器或已经拔掉的显示器。这里只保证窗口落在所有
    /// 显示器组成的虚拟屏幕范围内，且标题栏没有被推到屏幕外；不按主显示器工作区
    /// 缩小窗口，也不在边界正常时移动窗口。
    /// </summary>
    private void ClampToVirtualScreen()
    {
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        if (virtualScreen.Width <= 0 || virtualScreen.Height <= 0) return;

        var width = Width;
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) width = ActualWidth;
        var height = Height;
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0) height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var left = double.IsFinite(Left) ? Left : virtualScreen.Left;
        var top = double.IsFinite(Top) ? Top : virtualScreen.Top;
        var windowRect = new Rect(left, top, width, height);
        var titleBarHeight = Math.Max(SystemParameters.CaptionHeight, 1);
        var titleBarRect = new Rect(left, top, width, titleBarHeight);
        if (virtualScreen.IntersectsWith(windowRect) && virtualScreen.IntersectsWith(titleBarRect)) return;

        // 窗口贴边时保持左上角在内；窗口大于虚拟屏幕时优先保住顶部与左侧，
        // 让标题栏始终可抓取。
        var maxLeft = Math.Max(virtualScreen.Left, virtualScreen.Right - width);
        var maxTop = Math.Max(virtualScreen.Top, virtualScreen.Bottom - height);
        Left = Math.Clamp(left, virtualScreen.Left, maxLeft);
        Top = Math.Clamp(top, virtualScreen.Top, maxTop);
    }

    private void ApplyPageLayout() => PageContent.Margin = _pageMargin;

    private void ApplyWindowMetrics(IReadOnlyDictionary<string, object?> values)
    {
        if (values.TryGetValue("startup.width", out var width) && width is int startupWidth) Width = startupWidth;
        if (values.TryGetValue("startup.height", out var height) && height is int startupHeight) Height = startupHeight;
        if (values.TryGetValue("shell.window.minWidth", out var minWidth) && minWidth is int windowMinWidth) MinWidth = windowMinWidth;
        if (values.TryGetValue("shell.window.minHeight", out var minHeight) && minHeight is int windowMinHeight) MinHeight = windowMinHeight;
    }

    internal void ApplyLayoutSettings(IReadOnlyDictionary<string, object?> values)
    {
        if (values.TryGetValue("shell.page.marginLeft", out var left) && left is int marginLeft &&
            values.TryGetValue("shell.page.marginTop", out var top) && top is int marginTop &&
            values.TryGetValue("shell.page.marginRight", out var right) && right is int marginRight &&
            values.TryGetValue("shell.page.marginBottom", out var bottom) && bottom is int marginBottom)
            _pageMargin = new Thickness(marginLeft, marginTop, marginRight, marginBottom);
        ApplyPageLayout();
    }
}
