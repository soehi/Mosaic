using Mosaic.Contracts;
using Mosaic.DesktopPresence.Contracts;

namespace Mosaic.DesktopPresence.Core;

public sealed class PresenceController(
    IDesktopWindowHost host, IDesktopPresenceSurface surface, IDiagnosticSink diagnostics) : IDesktopPresenceApi
{
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly object _lifecycleSync = new();
    private Task<ExitRequestResult>? _exitTask;
    private Task<OperationResult>? _stopTask;
    private bool _stopped;
    private MainWindowPresentation[] _showTiming = [MainWindowPresentation.Hidden];
    private bool _subscribed;
    public DesktopPresenceState State { get; private set; } = DesktopPresenceState.MainVisible;
    public DesktopCloseBehavior CloseBehavior { get; private set; } = DesktopCloseBehavior.Exit;
    public void Configure(DesktopCloseBehavior behavior) => CloseBehavior = behavior;

    // Timing picks the main-window presentations that keep the edge entry visible. Resident (hidden
    // main window) is the default; Minimized adds the minimized state; Always keeps it permanent.
    public void ConfigureShowTiming(MainWindowPresentation[] presentations)
    {
        _showTiming = presentations.Length == 0 ? [MainWindowPresentation.Hidden] : presentations;
        if (!_subscribed && host is { } h)
        {
            h.PresentationChanged += OnPresentationChanged;
            _subscribed = true;
        }
        _ = EvaluateEdgeAsync();
    }

    private void OnPresentationChanged(object? sender, EventArgs e) => _ = EvaluateEdgeAsync();

    private async Task EvaluateEdgeAsync()
    {
        try
        {
            await _requests.WaitAsync();
            try
            {
                if (_stopped || State == DesktopPresenceState.Exiting) return;
                var wanted = State is DesktopPresenceState.MainVisible or DesktopPresenceState.ParkPending
                    ? _showTiming.Contains(host.CurrentPresentation)
                    : true;
                await surface.SetEdgeVisibleAsync(wanted);
            }
            finally { _requests.Release(); }
        }
        catch (Exception exception) { Report(exception); }
    }

    public Task<OperationResult> RequestParkAsync(CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        if (State != DesktopPresenceState.MainVisible) return;
        State = DesktopPresenceState.ParkPending;
        try
        {
            await surface.ShowEdgeAsync(cancellationToken);
            await host.HideMainWindowAsync();
            State = DesktopPresenceState.ResidentIdle;
        }
        catch
        {
            State = DesktopPresenceState.MainVisible;
            try { await host.RestoreMainWindowAsync(); }
            finally { await surface.HideEdgeAsync(); }
            throw;
        }
    }, cancellationToken);

    public Task<OperationResult> RequestRestoreAsync(CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        // A failed companion cleanup must not take away the user's route back to the main window.
        try { await surface.ClosePopupAsync(); } catch (Exception exception) { Report(exception); }
        await host.RestoreMainWindowAsync();
        State = DesktopPresenceState.MainVisible;
        await surface.SetEdgeVisibleAsync(_showTiming.Contains(host.CurrentPresentation));
    }, cancellationToken);

    public Task<OperationResult> RequestPopupAsync(CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        // The edge entry can be visible while the main window is merely minimized (showTiming); the
        // quick peek opens from any presentation as long as the entry is showing.
        if (State is DesktopPresenceState.ParkPending) return;
        if (State == DesktopPresenceState.MainVisible && !_showTiming.Contains(host.CurrentPresentation)) return;
        if (State is DesktopPresenceState.PopupOpen or DesktopPresenceState.PopupError)
        {
            await surface.ClosePopupAsync();
            State = DesktopPresenceState.ResidentIdle;
            return;
        }
        State = DesktopPresenceState.PopupLoading;
        try
        {
            await surface.ShowPopupAsync(cancellationToken);
            State = DesktopPresenceState.PopupOpen;
        }
        catch { State = DesktopPresenceState.PopupError; throw; }
    }, cancellationToken);

    public Task<OperationResult> RequestDismissAsync(CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        await surface.ClosePopupAsync();
        if (State != DesktopPresenceState.MainVisible) State = DesktopPresenceState.ResidentIdle;
    }, cancellationToken);

    public Task<OperationResult> RequestRefreshAsync(CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        if (State is not (DesktopPresenceState.PopupOpen or DesktopPresenceState.PopupError)) return;
        await surface.ClosePopupAsync();
        State = DesktopPresenceState.PopupLoading;
        try { await surface.ShowPopupAsync(cancellationToken); State = DesktopPresenceState.PopupOpen; }
        catch { State = DesktopPresenceState.PopupError; throw; }
    }, cancellationToken);

    // 退出与停止不占用 _requests：host 退出回调会走 shell.CanCloseAsync（等待页面离开设置页），
    // 而页面离开又可能等待本模块的设置应用（RequestRefreshAsync 走 _requests）。两者若共享
    // 同一把锁就会形成跨模块等待环；改为生命周期任务 single-flight，普通驻留请求在停止态直接拒绝。
    public Task<ExitRequestResult> RequestExitAsync(CancellationToken cancellationToken = default)
    {
        Task<ExitRequestResult> exit;
        lock (_lifecycleSync)
        {
            if (_stopped || State == DesktopPresenceState.Exiting) return Task.FromResult(ExitRequestResult.Accepted);
            if (_exitTask is not null) exit = _exitTask;
            else
            {
                exit = ExecuteExitAsync();
                _exitTask = exit;
                ClearWhenCompleted(exit, () => { if (ReferenceEquals(_exitTask, exit)) _exitTask = null; });
            }
        }
        return exit.WaitAsync(cancellationToken);
    }

    private async Task<ExitRequestResult> ExecuteExitAsync()
    {
        try
        {
            var result = await host.RequestApplicationExitAsync(CancellationToken.None);
            if (result == ExitRequestResult.Accepted) State = DesktopPresenceState.Exiting;
            return result;
        }
        catch (Exception exception) { Report(exception); return ExitRequestResult.Failed; }
    }

    public Task<OperationResult> StopAsync(CancellationToken cancellationToken = default)
    {
        Task<OperationResult> stop;
        lock (_lifecycleSync)
        {
            if (_stopped) return Task.FromResult(OperationResult.Success());
            if (_stopTask is not null) stop = _stopTask;
            else
            {
                stop = StopCoreAsync();
                _stopTask = stop;
                ClearWhenCompleted(stop, () => { if (ReferenceEquals(_stopTask, stop)) _stopTask = null; });
            }
        }
        return stop.WaitAsync(cancellationToken);
    }

    private void ClearWhenCompleted(Task task, Action clear)
    {
        _ = task.ContinueWith(_ =>
        {
            lock (_lifecycleSync) clear();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<OperationResult> StopCoreAsync()
    {
        lock (_lifecycleSync) { _stopped = true; State = DesktopPresenceState.Exiting; }
        try { await surface.StopAsync(); return OperationResult.Success(); }
        catch (Exception exception) { Report(exception); return Failure(); }
    }

    private async Task<OperationResult> RunAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken);
        try
        {
            if (_stopped || State == DesktopPresenceState.Exiting)
                return OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "Desktop presence is stopping."));
            await action();
            return OperationResult.Success();
        }
        catch (Exception exception) { Report(exception); return Failure(); }
        finally { _requests.Release(); }
    }

    private void Report(Exception exception)
    {
        try { diagnostics.Report(Guid.NewGuid().ToString("N"), exception); } catch { }
    }
    private static OperationResult Failure() => OperationResult.Failure(new(ErrorCodes.InternalError, "无法完成驻留操作，请恢复主窗口后重试。"));
}

public static class PresenceActivationRules
{
    public static bool Matches(EdgeActivationMode mode, int clickCount, bool hoverElapsed = false) => mode switch
    {
        EdgeActivationMode.Hover => hoverElapsed,
        EdgeActivationMode.SingleClick => clickCount == 1,
        EdgeActivationMode.DoubleClick => clickCount == 2,
        _ => false
    };
}
