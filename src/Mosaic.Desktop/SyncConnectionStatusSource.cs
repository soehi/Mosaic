using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop;

/// <summary>
/// 把账户与同步模块的状态收敛为任务页可直接消费的连接状态。
/// 账户/同步模块在任务 UI 之后装配，因此通过访问器延迟绑定，只在已登录时订阅同步状态。
/// </summary>
internal sealed class SyncConnectionStatusSource : ITasksConnectionStatus, IDisposable
{
    private readonly Func<IAuthApi?> _authAccessor;
    private readonly Func<ISyncApi?> _syncAccessor;
    private readonly IDiagnosticSink? _diagnostics;
    private readonly TasksConnectionFailureWindow _failureWindow = new();
    private readonly object _gate = new();
    private IAuthApi? _auth;
    private ISyncApi? _sync;
    private TasksConnectionStatus _current = TasksConnectionStatus.Connected();
    private int _refreshRunning;
    private int _refreshPending;
    private bool _disposed;

    internal SyncConnectionStatusSource(Func<IAuthApi?> authAccessor, Func<ISyncApi?> syncAccessor, IDiagnosticSink? diagnostics = null)
    {
        _authAccessor = authAccessor;
        _syncAccessor = syncAccessor;
        _diagnostics = diagnostics;
    }

    public event EventHandler? Changed;

    public TasksConnectionStatus Current
    {
        get { lock (_gate) return _current; }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _refreshRunning, 1) == 1)
        {
            // 合并刷新期间到达的事件，避免丢掉最后一次状态变化。
            Interlocked.Exchange(ref _refreshPending, 1);
            return;
        }
        try
        {
            do
            {
                Interlocked.Exchange(ref _refreshPending, 0);
                await RefreshCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            while (Interlocked.Exchange(ref _refreshPending, 0) == 1);
        }
        finally { Volatile.Write(ref _refreshRunning, 0); }
    }

    public async Task RetryAsync(CancellationToken cancellationToken = default)
    {
        Attach();
        IAuthApi? auth;
        ISyncApi? sync;
        lock (_gate) { auth = _auth; sync = _sync; }
        if (auth?.State.Status == AuthStatus.SignedIn && sync is not null)
        {
            try { await sync.SynchronizeAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // 同步失败会由 SyncStatus.LastError 呈现，连接状态只负责映射；异常本身仍要留诊断。
                Report("desktop.connection.retry", ex);
            }
        }
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        Attach();
        IAuthApi? auth;
        ISyncApi? sync;
        lock (_gate) { auth = _auth; sync = _sync; }

        if (auth is null)
        {
            _failureWindow.Reset();
            Publish(TasksConnectionStatusMapper.Evaluate(false, null, Current.LastSuccessAtUtc));
            return;
        }

        var signedIn = auth.State.Status == AuthStatus.SignedIn;
        if (!signedIn || sync is null)
        {
            // 未登录时不查询同步状态；Evaluate(false, ...) 保证即使保留旧错误码也视为已连接。
            _failureWindow.Reset();
            Publish(TasksConnectionStatusMapper.Evaluate(false, null, Current.LastSuccessAtUtc));
            return;
        }

        try
        {
            var result = await sync.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            // 读取失败（例如同步模块正在关闭）时保留上一状态，避免横幅无故消失。
            if (!result.IsSuccess) return;

            var observed = TasksConnectionStatusMapper.Evaluate(
                true,
                result.Value.LastError,
                result.Value.LastSuccessAtUtc ?? Current.LastSuccessAtUtc);
            // 连续 5 次传输层失败才显示「服务器未连接」，避免偶发一次断网就弹横幅。
            _failureWindow.Observe(observed, result.Value.IsRunning, result.Value.LastAttemptAtUtc);
            Publish(_failureWindow.Present(observed));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // 读取状态是尽力而为，保留上一状态，等下一次事件再刷新；异常必须留诊断，避免静默失败。
            Report("desktop.connection.refresh", ex);
        }
    }

    private void Report(string correlationId, Exception exception)
    {
        // 诊断本身失败不能影响连接状态刷新。
        try { _diagnostics?.Report(correlationId, exception); } catch { }
    }

    private void Attach()
    {
        IAuthApi? auth;
        ISyncApi? sync;
        try
        {
            auth = _authAccessor();
            sync = _syncAccessor();
        }
        catch (Exception ex)
        {
            // 账户/同步模块尚未装配或正在关闭：保持上一次绑定，但要记录原因。
            Report("desktop.connection.attach", ex);
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;
            if (!ReferenceEquals(_auth, auth))
            {
                if (_auth is not null) _auth.StateChanged -= OnAuthStateChanged;
                _auth = auth;
                if (_auth is not null) _auth.StateChanged += OnAuthStateChanged;
            }

            var target = auth?.State.Status == AuthStatus.SignedIn ? sync : null;
            if (!ReferenceEquals(_sync, target))
            {
                if (_sync is not null) _sync.StateChanged -= OnSyncStateChanged;
                _sync = target;
                if (_sync is not null) _sync.StateChanged += OnSyncStateChanged;
            }
        }
    }

    private void OnAuthStateChanged(object? sender, EventArgs e) => QueueRefresh();

    private void OnSyncStateChanged(object? sender, EventArgs e) => QueueRefresh();

    private void QueueRefresh() => _ = RefreshAsync();

    private void Publish(TasksConnectionStatus status)
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed) return;
            changed = _current != status;
            _current = status;
        }
        if (!changed) return;
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception) { /* 订阅方异常不能中断同步模块的状态通知链路。 */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_auth is not null) _auth.StateChanged -= OnAuthStateChanged;
            if (_sync is not null) _sync.StateChanged -= OnSyncStateChanged;
            _auth = null;
            _sync = null;
        }
    }
}
