using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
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
    private readonly TextBox _code = new()
    {
        Width = 168,
        MinHeight = 54,
        Padding = new Thickness(12, 4, 12, 4),
        FontSize = 26,
        MaxLength = 6,
        TextAlignment = TextAlignment.Left,
        VerticalContentAlignment = VerticalAlignment.Center,
    };
    private readonly Button _approve = new() { Content = "连接手机", Margin = new Thickness(12, 0, 0, 0), IsEnabled = false, IsDefault = true };
    private readonly string _requestKey = Guid.NewGuid().ToString("N");
    private string? _reference;
    private MobilePairingState _state;
    private bool _submitting;
    private bool _closePending;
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
        System.Windows.Automation.AutomationProperties.SetName(_code, "6 位手机配对码");
        InputMethod.SetIsInputMethodEnabled(_code, false);
        _code.PreviewTextInput += (_, args) => args.Handled = !args.Text.All(char.IsAsciiDigit);
        DataObject.AddPastingHandler(_code, (_, args) =>
        {
            if (args.DataObject.GetData(DataFormats.UnicodeText) is not string text || !text.All(char.IsAsciiDigit))
                args.CancelCommand();
        });
        _code.TextChanged += (_, _) => UpdateApproval();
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
            if (_state is MobilePairingState.Waiting or MobilePairingState.Pending && _reference is { } reference)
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
        try
        {
            var result = await _pairing.StartAsync(_requestKey, _stop.Token);
            if (_stop.IsCancellationRequested) return;
            if (!result.IsSuccess)
            {
                ShowError(result.Error?.Code, result.Error?.Message);
                return;
            }
            _reference = result.Value.Reference;
            _qr.Source = PairingQrCode.Render(result.Value.ConnectUri.AbsoluteUri);
            _qr.Visibility = Visibility.Visible;
            _status.Text = "请用手机小组件扫码，再输入组件显示的 6 位配对码。";
            _confirmation.Visibility = Visibility.Visible;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_confirmation.IsVisible)
                    Keyboard.Focus(_code);
            }, DispatcherPriority.Input, _stop.Token);
            _ = MonitorAsync(_reference, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal bool IsBound => _state == MobilePairingState.Consumed;

    private bool CanApprove => _state == MobilePairingState.Pending && !_submitting
        && _code.Text.Length == _code.MaxLength && _code.Text.All(char.IsAsciiDigit);

    private void UpdateApproval() => _approve.IsEnabled = CanApprove;

    private async Task ApproveAsync()
    {
        if (_reference is null || !CanApprove) return;
        _submitting = true;
        UpdateApproval();
        try
        {
            var result = await _pairing.ApproveAsync(_reference, _code.Text, _stop.Token);
            if (_stop.IsCancellationRequested || _state != MobilePairingState.Pending) return;
            if (result.IsSuccess)
                ShowState(MobilePairingState.Approved);
            else
                _status.Text = result.Error?.Code == "mobile.approval_invalid"
                    ? "配对码不匹配，请检查手机小组件上的配对码。"
                    : Explain(result.Error?.Code, result.Error?.Message);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            _submitting = false;
            UpdateApproval();
        }
    }

    private async Task MonitorAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _pairing.GetStatusAsync(reference, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!result.IsSuccess)
                    _status.Text = Explain(result.Error?.Code, result.Error?.Message);
                else if (result.Value.State != _state
                    && !(_state == MobilePairingState.Approved && result.Value.State == MobilePairingState.Pending))
                    ShowState(result.Value.State);

                if (_state is MobilePairingState.Consumed or MobilePairingState.Expired or MobilePairingState.Denied or MobilePairingState.Cancelled)
                    return;
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void ShowState(MobilePairingState state)
    {
        _state = state;
        _status.Text = state switch
        {
            MobilePairingState.Waiting => "请用手机小组件扫码，再输入组件显示的 6 位配对码。",
            MobilePairingState.Pending => "请输入手机小组件显示的 6 位配对码。",
            MobilePairingState.Approved => "已确认，正在等待手机完成连接。",
            MobilePairingState.Consumed => AuthLocalization.Localize("Auth.Mobile.BindingComplete", "手机已绑定，可以关闭此窗口。"),
            _ => "配对已失效，请关闭窗口后重试。",
        };
        _confirmation.Visibility = state is MobilePairingState.Waiting or MobilePairingState.Pending
            ? Visibility.Visible : Visibility.Collapsed;
        if (IsBound)
        {
            _qr.Visibility = Visibility.Collapsed;
            _downloadHint.Visibility = Visibility.Collapsed;
        }
        UpdateApproval();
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
