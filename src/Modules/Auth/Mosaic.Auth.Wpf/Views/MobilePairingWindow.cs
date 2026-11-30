using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Auth.Wpf.Internal;
using Mosaic.Presentation.Wpf;

namespace Mosaic.Auth.Wpf.Views;

internal sealed class MobilePairingWindow : Window
{
    private readonly IAuthApi _auth;
    private readonly IMobilePairingApi _pairing;
    private readonly CancellationTokenSource _stop = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 400, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Image _qr = new() { Width = 260, Height = 260, Margin = new Thickness(0, 18, 0, 18), Visibility = Visibility.Collapsed };
    private readonly StackPanel _confirmation = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly TextBlock _downloadHint = new()
    {
        Text = "扫码后若手机未安装 Mosaic，会先打开下载页；安装后再次扫码或点页面上的「打开组件」即可继续绑定。",
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        MaxWidth = 400,
        Margin = new Thickness(0, 14, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Center,
        FontSize = 12,
        Opacity = 0.72,
    };
    private readonly TextBox _code = new() { Width = 118, Height = 34, FontSize = 22, MaxLength = 6, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly Button _approve = new() { Content = "连接手机", Margin = new Thickness(12, 0, 0, 0), IsEnabled = false };
    private string? _reference;
    private bool _closePending;
    private bool _paired;
    private bool _started;

    public MobilePairingWindow(IAuthApi auth, IMobilePairingApi pairing)
    {
        _auth = auth;
        _pairing = pairing;
        Title = "连接 Mosaic 手机端";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, MosaicTheme.SurfaceMutedBrushKey);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(_status);
        panel.Children.Add(_qr);
        _code.TextChanged += (_, _) => _approve.IsEnabled = _code.Text.Length == 6;
        _approve.Click += async (_, _) => await ApproveAsync();
        _confirmation.Children.Add(_code);
        _confirmation.Children.Add(_approve);
        panel.Children.Add(_confirmation);
        panel.Children.Add(_downloadHint);
        Content = panel;
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) =>
        {
            _auth.StateChanged -= OnAuthStateChanged;
            if (!_paired && _reference is { } reference)
                _ = _pairing.CancelAsync(reference, CancellationToken.None);
            _stop.Cancel();
            _stop.Dispose();
        };
        _auth.StateChanged += OnAuthStateChanged;
    }

    internal async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        _status.Text = "正在准备安全配对…";
        var result = await _pairing.StartAsync(null, _stop.Token);
        if (_stop.IsCancellationRequested) return;
        if (!result.IsSuccess)
        {
            ShowError(result.Error?.Code, result.Error?.Message);
            return;
        }
        _reference = result.Value.Reference;
        _qr.Source = PairingQrCode.Render(result.Value.ConnectUri.AbsoluteUri);
        _qr.Visibility = Visibility.Visible;
        _status.Text = "用手机 Mosaic 扫描二维码，然后输入手机显示的 6 位确认码。";
        _confirmation.Visibility = Visibility.Visible;
        _code.Focus();
        _ = MonitorAsync(_reference);
    }

    private async Task ApproveAsync()
    {
        if (_reference is null || _code.Text.Length != 6) return;
        _approve.IsEnabled = false;
        var result = await _pairing.ApproveAsync(_reference, _code.Text, _stop.Token);
        if (_stop.IsCancellationRequested) return;
        if (!result.IsSuccess)
        {
            _status.Text = result.Error?.Code == "mobile.approval_invalid" ? "确认码不匹配，请检查手机上的确认码。" : Explain(result.Error?.Code, result.Error?.Message);
            _approve.IsEnabled = true;
            return;
        }
        _status.Text = "已确认，正在等待手机完成连接。";
    }

    private async Task MonitorAsync(string reference)
    {
        while (!_stop.IsCancellationRequested)
        {
            var result = await _pairing.GetStatusAsync(reference, _stop.Token);
            if (_stop.IsCancellationRequested) return;
            if (!result.IsSuccess)
            {
                _status.Text = Explain(result.Error?.Code, result.Error?.Message);
                await DelayAsync();
                continue;
            }
            switch (result.Value.State)
            {
                case MobilePairingState.Approved:
                case MobilePairingState.Consumed:
                    _paired = true;
                    _status.Text = "手机已连接，可以关闭此窗口。";
                    _confirmation.Visibility = Visibility.Collapsed;
                    return;
                case MobilePairingState.Expired:
                case MobilePairingState.Denied:
                case MobilePairingState.Cancelled:
                    _status.Text = "配对已失效，请关闭窗口后重试。";
                    _confirmation.Visibility = Visibility.Collapsed;
                    return;
            }
            await DelayAsync();
        }
    }

    private async Task DelayAsync()
    {
        try { await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => OnAuthStateChanged(sender, e)); return; }
        if (_auth.State.Status != AuthStatus.SignedIn && _closePending)
        {
            _closePending = false;
            _status.Text = "登录状态已更新，配对窗口保持打开；重新登录后再试。";
        }
    }

    private void ShowError(string? code, string? message)
    {
        _closePending = code == AuthErrorCodes.TokenExpired;
        _status.Text = Explain(code, message);
    }

    private static string Explain(string? code, string? message) => code switch
    {
        AuthErrorCodes.TokenExpired or AuthErrorCodes.ReauthRequired => "登录已过期，请重新登录后再试。",
        "mobile.unavailable" => "服务器的手机组件安装包或发布清单尚未就绪。",
        "mobile.https_required" => "请通过 HTTPS 或受信任反向代理使用配对。",
        "mobile.approval_invalid" => "确认码或配对引用不正确。",
        "mobile.rate_limited" => "请求过于频繁，请稍后再试。",
        "network.unavailable" or "request.timeout" or AuthErrorCodes.NetworkUnavailable => "无法连接配对服务，请检查网络和服务器地址。",
        ErrorCodes.NotFound or "MethodNotAllowed" => "此服务器还未上线手机配对功能。",
        _ => message ?? "配对暂不可用，请稍后重试。",
    };
}
