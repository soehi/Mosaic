using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Mosaic.DesktopPresence.Contracts;
using Mosaic.Shell.Wpf;

namespace Mosaic.Desktop;

internal sealed class ShutdownCoordinator(ShellWindow shell, Bootstrapper bootstrapper, Func<Task> completed, Action<Exception> failure)
{
    private bool _requesting;
    private bool _accepted;
    private bool _final;
    private Task? _cleanup;
    internal void Attach() => shell.Closing += Closing;

    // R2-2：驻留分支的守卫入口。驻留（隐藏主窗口）前必须先过当前页面的离开守卫——
    // shell.CanCloseAsync → ShellViewModel.CanCloseAsync → 当前页面 Controller.CanLeaveAsync。
    // 页面拒绝离开（未保存编辑/待添加附件）时返回 false，调用方必须中止驻留。
    // 抽成独立入口，保证驻留路径只有这一处判定，便于回归用例锁定顺序。
    internal async Task<bool> ShouldParkAsync() => await shell.CanCloseAsync();

    private async void Closing(object? sender, CancelEventArgs e)
    {
        if (_final) return;
        e.Cancel = true;
        if (_accepted || _requesting) return;
        try
        {
            await Task.Yield();
            if (bootstrapper.Presence is { CloseBehavior: DesktopCloseBehavior.Reside } presence)
            {
                // 驻留前先走页面级离开守卫：带未保存编辑/待添加附件时弹出三键对话框，
                // 选择取消则留在应用（不驻留），选择保存或放弃后再驻留。
                _requesting = true;
                bool canLeave;
                try { canLeave = await ShouldParkAsync(); }
                finally { _requesting = false; }
                if (!canLeave) return;
                var parked = await presence.RequestParkAsync();
                if (!parked.IsSuccess)
                    MessageBox.Show(shell, parked.Error!.Message, "Mosaic", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else await RequestExitAsync();
        }
        catch (Exception ex) { Report(ex); }
    }

    // Acceptance and cleanup are separate so a module never waits on its own Exit request.
    internal async Task<ExitRequestResult> RequestExitAsync(CancellationToken cancellationToken = default)
    {
        if (_accepted) return ExitRequestResult.Accepted;
        if (_requesting) return ExitRequestResult.Cancelled;
        _requesting = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await shell.CanCloseAsync()) return ExitRequestResult.Cancelled;
            cancellationToken.ThrowIfCancellationRequested();
            if(bootstrapper.Floating is {} floating)
            {
                while(true)
                {
                    var prepared=await floating.PrepareExitAsync();
                    if (prepared.IsSuccess) break;
                    if (prepared.Error!.Code == Mosaic.Contracts.ErrorCodes.Canceled) return ExitRequestResult.Cancelled;
                    shell.Show();
                    var choice=MessageBox.Show(shell,prepared.Error.Message+"\n是：重试；否：丢弃未保存的浮窗正文和布局并退出；取消：返回应用。","Mosaic",MessageBoxButton.YesNoCancel,MessageBoxImage.Warning);
                    if(choice==MessageBoxResult.Cancel)return ExitRequestResult.Cancelled;
                    if(choice==MessageBoxResult.No){floating.AllowUnsavedExit();break;}
                }
            }
            // N56：接受退出后不再禁用主窗口。IsEnabled=false 会让 WPF 立即把整个窗体渲染成灰态，
            // 而真正关闭要等 ContextIdle 清理，用户会看到任务清单闪一下灰屏。窗口保持原有外观，
            // 由 _accepted 阻止重复进入关闭流程、_cleanup 保证清理只执行一次。
            _accepted = true;
            _ = shell.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => { _cleanup ??= FinishExitAsync(); }));
            return ExitRequestResult.Accepted;
        }
        catch (Exception ex) { Report(ex); return ExitRequestResult.Failed; }
        finally { _requesting = false; }
    }

    internal Task ForceExitAsync()
    {
        _accepted = true;
        return _cleanup ??= FinishExitAsync();
    }

    private async Task FinishExitAsync()
    {
        try
        {
            var cleanup = CleanupAsync();
            while (await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(10))) != cleanup)
            {
                shell.Show();
                if (MessageBox.Show(shell,
                    DesktopLocalization.Localize(
                        "Desktop.Shutdown.Pending",
                        "仍在等待已接受的操作完成。选择“是”继续等待；选择“否”强制退出（保存结果可能未知，重启后请确认）。"),
                    DesktopLocalization.Localize("Desktop.Shutdown.Title", "正在关闭 Mosaic"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) == MessageBoxResult.No)
                    Environment.Exit(2);
            }
            await cleanup;
        }
        catch (Exception ex) { Report(ex); }
        finally
        {
            _final = true;
            try { shell.Close(); } catch (Exception ex) { Report(ex); }
            try { await completed(); } catch (Exception ex) { Report(ex); }
        }
    }

    private async Task CleanupAsync()
    {
        var errors = new List<Exception>();
        if (bootstrapper.Presence is { } presence)
        {
            try { await presence.StopAsync(); } catch (Exception ex) { errors.Add(ex); }
        }
        try { await shell.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
        try { await bootstrapper.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
    private void Report(Exception exception)
    {
        try { failure(exception); } catch { }
    }
}
