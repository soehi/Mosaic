using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using System.Globalization;
using Mosaic.Settings.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Sync.Core.Internal;
using Mosaic.Tasks.Contracts;
using Mosaic.Tasks.Persistence.Contracts;
using System.Threading.Channels;

namespace Mosaic.Sync.Core;

public sealed record SyncDependencies(
    IAuthApi Auth,
    ISyncTransport Transport,
    ITaskTransferApi Tasks,
    ILocalSyncStore Store,
    ISettingsCore Settings,
    IModuleExecutionGate Gate,
    IDiagnosticSink Diagnostics,
    ISettingsRestoreTransaction? SettingsRestore = null,
    ISettingsRestoreValidator? SettingsValidator = null,
    TimeProvider? Clock = null,
    ITaskChangeSource? TaskChanges = null);

public sealed class SyncModule : IModuleActivation
{
    private readonly SyncService _service;
    private readonly GuardedSyncApi _api;
    private readonly IAuthApi _auth;
    private readonly ISettingsCore _settings;
    private readonly IModuleExecutionGate _gate;
    private readonly IDiagnosticSink _diagnostics;
    private readonly TimeProvider _clock;
    private readonly ITaskChangeSource? _taskChanges;
    private readonly SyncOptions _options = new();
    private readonly ILocalSyncStore _store;
    private readonly ISyncTransport _transport;
    private readonly ISyncStreamClient? _streamClient;
    // 等待期间的唤醒信号：登录、设置改间隔、停止都通过它打断 Task.Delay，避免轮询。
    private TaskCompletionSource<bool> _wakeSignal = NewSignal();
    // 实时同步专用唤醒信号：释放一次即表示一次登录/登出/换服务器事件，不会丢信号。
    private readonly SemaphoreSlim _streamWake = new(0);
    // change 触发的同步请求：true 表示 hello/重连后的立即同步，false 表示需要 500ms 防抖。
    private readonly Channel<bool> _streamSyncQueue = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });
    private int _uploadDue;
    private IDisposable? _settingsRegistration;
    private IDisposable? _taskChangeSubscription;
    private EventHandler? _authChanged;
    private CancellationTokenSource? _autoSync;
    private Task? _autoSyncLoop;
    private CancellationTokenSource? _streamLifecycle;
    private CancellationTokenSource? _streamSession;
    private Task? _streamSupervisor;
    private Task? _streamSyncLoop;
    // 断流补同步：WebSocket 未连通（未 hello 或退避重连中）时按间隔查询 GET /v1/sync/state。
    private Task? _streamStateLoop;
    private int _streamConnected;
    private TimeSpan _streamStateInterval = TimeSpan.FromSeconds(30);

    public SyncModule(SyncDependencies dependencies)
    {
        _auth = dependencies.Auth;
        _settings = dependencies.Settings;
        _gate = dependencies.Gate;
        _diagnostics = dependencies.Diagnostics;
        _clock = dependencies.Clock ?? TimeProvider.System;
        _taskChanges = dependencies.TaskChanges;
        _transport = dependencies.Transport;
        _streamClient = dependencies.Transport as ISyncStreamClient;
        _store = dependencies.Store;
        _service = new(dependencies.Auth, dependencies.Transport, dependencies.Store, _clock, dependencies.Settings, dependencies.SettingsRestore, dependencies.SettingsValidator, dependencies.Tasks);
        _api = new GuardedSyncApi(_service, dependencies.Gate, dependencies.Diagnostics);
    }

    public static ModuleManifest Definition { get; } = new(
        "sync-core",
        [new("sync.api", 1)],
        [new("auth.api", 1), new("sync.transport", 1), new("tasks.transfer", 1), new("tasks.sync.store", 1), new("settings.api", 1)],
        "Synchronizes tasks through durable v2 commands, receipts and snapshots.");

    public ModuleManifest Manifest => Definition;

    public ISyncApi Api => _api;

    /// <summary>
    /// WebSocket 未连通时状态轮询的间隔；默认 30 秒。测试可注入更短值，生产可用此属性调整。
    /// </summary>
    public TimeSpan StreamStateInterval
    {
        get => _streamStateInterval;
        set => _streamStateInterval = value > TimeSpan.Zero ? value : TimeSpan.FromSeconds(30);
    }

    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _settingsRegistration ??= _settings.Register(new SyncSettingsSource(_options, RetimeAutoSync));
        // 激活时先读出已落盘的设置：自动备份的开关与间隔必须在后台循环启动前就是用户保存的值，
        // 否则首次运行会把“已关闭的备份”当成默认开启。
        var values = await _settings.GetValuesAsync(cancellationToken).ConfigureAwait(false);
        if (!values.IsSuccess) throw new InvalidOperationException("同步设置读取失败。", new Exception(values.Error?.Message));
        _options.Apply(values.Value);

        _authChanged ??= (_, _) => OnAuthChanged();
        _auth.StateChanged += _authChanged;
        // 一次保存只发布一条任务变更；它必须立即排队上传，不能等下一个 60 秒周期。
        _taskChangeSubscription ??= _taskChanges?.Subscribe(OnTaskChanged);
        _gate.Activate();

        _autoSync = new CancellationTokenSource();
        _autoSyncLoop = AutoSyncLoopAsync(_autoSync.Token);

        // 实时通道是可选的传输能力：进程存活期间保持连接，任何异常都不影响定时与手动同步。
        _streamLifecycle = new CancellationTokenSource();
        _streamSyncLoop = StreamSyncLoopAsync(_streamLifecycle.Token);
        _streamSupervisor = StreamSupervisorAsync(_streamLifecycle.Token);
        _streamStateLoop = StreamStateLoopAsync(_streamLifecycle.Token);
    }

    public async Task StopAsync()
    {
        _taskChangeSubscription?.Dispose();
        _taskChangeSubscription = null;
        if (_authChanged is not null) _auth.StateChanged -= _authChanged;
        // 后台循环必须在注销设置源与关闭执行门之前取消并等待，循环内部不再持有设置与网关租约。
        if (_autoSync is { } autoSync)
        {
            await autoSync.CancelAsync().ConfigureAwait(false);
            if (_autoSyncLoop is { } loop)
            {
                try { await loop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            autoSync.Dispose();
            _autoSync = null;
            _autoSyncLoop = null;
        }
        if (_streamLifecycle is { } streamLifecycle)
        {
            // 退出登录或关闭模块必须立即断开：取消接收循环后再等两条后台任务收手。
            streamLifecycle.Cancel();
            CancelStreamSession();
            _streamSyncQueue.Writer.TryComplete();
            await IgnoreCancellationAsync(_streamSupervisor).ConfigureAwait(false);
            await IgnoreCancellationAsync(_streamSyncLoop).ConfigureAwait(false);
            await IgnoreCancellationAsync(_streamStateLoop).ConfigureAwait(false);
            _streamSession?.Dispose();
            _streamSession = null;
            _streamSupervisor = null;
            _streamSyncLoop = null;
            _streamStateLoop = null;
            streamLifecycle.Dispose();
            _streamLifecycle = null;
        }
        var result = await _settings.PrepareSourceStopAsync("sync-core").ConfigureAwait(false);
        if (!result.IsSuccess) throw new InvalidOperationException(result.Error!.Message);
        _settingsRegistration?.Dispose();
        _settingsRegistration = null;
        await _gate.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private void OnAuthChanged()
    {
        _service.RaiseForAuthChange();
        // 登录成功后立即备份一次，之后按设置里的间隔继续；登出由状态变化驱动，循环下一轮会自行跳过。
        if (_auth.State.Status == AuthStatus.SignedIn) ScheduleUpload();
        // 登录/登出/换服务器都要重建实时会话：登出立即断开，登录重新握手。
        WakeStream();
        CancelStreamSession();
    }

    private void OnTaskChanged(TaskChange _)
    {
        // 恢复整表也会走这里：上传只读快照，不会再次改动本地任务或触发第二轮回写。
        if (_auth.State.Status == AuthStatus.SignedIn) ScheduleUpload();
    }

    // 设置里的间隔或开关变化只打断当前等待，让循环按新间隔重新计时，不会顺带触发一次上传。
    private void RetimeAutoSync() => Wake();

    private void ScheduleUpload()
    {
        Interlocked.Exchange(ref _uploadDue, 1);
        Wake();
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        // 换掉当前信号再完成它：已捕获旧信号的等待立刻返回，之后的等待不会被同一事件穿透。
        var signal = Interlocked.Exchange(ref _wakeSignal, NewSignal());
        signal.TrySetResult(true);
    }

    /// <summary>等待一个自动备份间隔；返回 <c>true</c> 表示间隔到点，<c>false</c> 表示被唤醒或已停止。</summary>
    private async Task<bool> WaitForTickAsync(Task signal, CancellationToken cancellationToken)
    {
        var delay = Task.Delay(_options.AutoInterval, _clock, cancellationToken);
        if (ReferenceEquals(await Task.WhenAny(delay, signal).ConfigureAwait(false), delay))
        {
            try { await delay.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            return true;
        }
        // 被唤醒时放弃本次计时：停止时它会以取消结束，提前观察以避免未观测的任务异常。
        _ = delay.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return false;
    }

    private async Task AutoSyncLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var signal = Volatile.Read(ref _wakeSignal).Task;
            var elapsed = await WaitForTickAsync(signal, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return;
            var due = Interlocked.Exchange(ref _uploadDue, 0);
            // 间隔到点无条件备份；仅被唤醒时只有“登录后立即备份”需要动作，重定时只重新排队。
            if (!elapsed && due == 0) continue;
            try { await AutoSyncOnceAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                // 周期任务不能因为一次失败终止：记一条诊断后等下一轮重试。
                try { _diagnostics.Report(Guid.NewGuid().ToString("N"), exception); } catch { }
            }
        }
    }

    private async Task AutoSyncOnceAsync(CancellationToken cancellationToken)
    {
        // 未登录、备份开关关闭或自动备份关闭时静默跳过；这些都是用户可见的设置，不需要每轮报错。
        if (!_options.Enabled || !_options.AutoSyncEnabled) return;
        if (_auth.State is not { Status: AuthStatus.SignedIn, Server: not null }) return;
        // 上传后拉取远端增量，不能在后台静默覆盖本机 pending 编辑。
        await _api.SynchronizeAsync(cancellationToken).ConfigureAwait(false);
    }

    // ── 实时同步（sync.stream）────────────────────────────────────────────
    // 服务端只在通知帧里给 epoch/cursor/keys 提示，所有数据仍走 HTTP 同步端点。

    private async Task StreamSupervisorAsync(CancellationToken cancellationToken)
    {
        if (_streamClient is null) return;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_auth.State is { Status: AuthStatus.SignedIn, Server: not null } state)
            {
                var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _streamSession = session;
                var restart = false;
                try
                {
                    await StreamSessionAsync(new(state.Server), session.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested)
                {
                    // 登录状态没变（例如换服务器）要立刻用新状态重连，不能等下一次唤醒事件。
                    restart = _auth.State is { Status: AuthStatus.SignedIn, Server: not null };
                }
                catch (Exception)
                {
                    // 实时通道任何意外都不能终止进程内的定时与手动同步；等下一次唤醒再试。
                }
                finally
                {
                    if (ReferenceEquals(_streamSession, session)) _streamSession = null;
                    session.Dispose();
                }
                if (restart) continue;
            }
            await WaitForStreamWakeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>一次登录会话内的连接循环：能力探测→握手→收帧→按关闭码退避重连。</summary>
    private async Task StreamSessionAsync(ServerEndpoint endpoint, CancellationToken cancellationToken)
    {
        var attempts = 0;
        var everConnected = false;
        var refreshRetried = false;
        // 未 hello 不算连通：状态轮询在握手完成前仍按“断流”处理。
        Volatile.Write(ref _streamConnected, 0);
        while (!cancellationToken.IsCancellationRequested && IsCurrentSession(endpoint))
        {
            if (_streamClient is null) return;
            var access = await _auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (!access.IsSuccess)
            {
                await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // 未声明 stream 时停止订阅；探测失败只是传输错误，按退避重试。
            var supported = await _streamClient.SupportsStreamAsync(endpoint, access.Value, cancellationToken).ConfigureAwait(false);
            if (supported.IsSuccess && !supported.Value) return;
            if (!supported.IsSuccess)
            {
                await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var opened = await _streamClient.ConnectStreamAsync(endpoint, access.Value, cancellationToken).ConfigureAwait(false);
            if (!opened.IsSuccess)
            {
                await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // 重连成功即补一次完整同步；首次连接等 hello 再同步，避免握手与首同步重复。
            var syncedOnOpen = false;
            if (everConnected)
            {
                RequestStreamSync(immediate: true);
                syncedOnOpen = true;
            }
            everConnected = true;

            var closeCode = SyncStreamCloseCodes.Normal;
            var unsupported = false;
            try
            {
                await using var connection = opened.Value;
                while (!cancellationToken.IsCancellationRequested)
                {
                    var frame = await connection.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    if (frame is null)
                    {
                        closeCode = connection.CloseCode ?? SyncStreamCloseCodes.Normal;
                        break;
                    }
                    if (frame is SyncStreamFrame.Hello hello)
                    {
                        if (hello.Protocol != SyncStreamProtocol.Version
                            || !hello.Features.Contains(SyncStreamProtocol.Feature, StringComparer.Ordinal))
                        {
                            unsupported = true;
                            break;
                        }
                        // 收到合法 hello 说明连接稳定，退避计数归零。
                        attempts = 0;
                        Volatile.Write(ref _streamConnected, 1);
                        // hello 携带服务端权威 epoch/cursor：本次连接尚未因重连补过同步时补一次。
                        if (!syncedOnOpen)
                        {
                            RequestStreamSync(immediate: true);
                            syncedOnOpen = true;
                        }
                    }
                    else if (frame is SyncStreamFrame.Change change
                        && await IsRemoteChangeAsync(change, cancellationToken).ConfigureAwait(false))
                    {
                        RequestStreamSync(immediate: false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 断链/解码失败只影响本连接；由下面统一退避重连，不能冒泡打断定时与手动同步。
                closeCode = SyncStreamCloseCodes.Normal;
            }
            finally
            {
                // 连接结束（含取消/异常）即回到“断流”状态，状态轮询可在退避期间接管补同步。
                Volatile.Write(ref _streamConnected, 0);
            }

            if (unsupported || closeCode == SyncStreamCloseCodes.ProtocolUnsupported) return;
            if (closeCode == SyncStreamCloseCodes.TokenInvalid)
            {
                // 4001：刷新令牌后重连一次；再收到 4001 说明刷新也没救回来，停止订阅。
                if (refreshRetried) return;
                refreshRetried = true;
                await _auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                refreshRetried = false;
            }
            await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool IsCurrentSession(ServerEndpoint endpoint) =>
        _auth.State is { Status: AuthStatus.SignedIn, Server: { } server } && server.Equals(endpoint.BaseAddress);

    /// <summary>change 命中条件：非本机发起，且 epoch 变化或 cursor 前进。</summary>
    private async Task<bool> IsRemoteChangeAsync(SyncStreamFrame.Change change, CancellationToken cancellationToken)
    {
        if (string.Equals(change.OriginDeviceId, _auth.DeviceId.ToString("N"), StringComparison.OrdinalIgnoreCase)) return false;
        // 本地游标/epoch 以落盘存储为准：状态对象不一定在每个同步轮次后刷新 epoch。
        var epoch = await _store.GetEpochAsync(cancellationToken).ConfigureAwait(false);
        var cursor = await _store.GetCursorAsync(cancellationToken).ConfigureAwait(false);
        // 读不到本地游标时宁可多同步一次（安全方向），不能漏掉远端变更。
        if (!epoch.IsSuccess || !cursor.IsSuccess) return true;
        return epoch.Value is null
            || !string.Equals(change.Epoch, epoch.Value, StringComparison.Ordinal)
            || change.Cursor > cursor.Value;
    }

    // ── 断流补同步（GET /v1/sync/state）──────────────────────────────────
    // WebSocket 未连通（未 hello 或断线退避重连中）时，以低成本状态轮询发现落后；
    // 只有 epoch 变化或服务端 cursor 前进才排一次完整同步（先推 outbox 再拉）。
    // 查询本身失败只按既有退避重试，不进入同步状态，也不影响手动同步。

    private async Task StreamStateLoopAsync(CancellationToken cancellationToken)
    {
        var attempts = 0;
        // 首轮也等一个完整间隔：连接刚建立/刚登录时由 hello 或自动备份先补同步，
        // 避免在模块激活瞬间额外发请求。
        var firstInterval = _streamStateInterval > TimeSpan.Zero ? _streamStateInterval : TimeSpan.FromSeconds(30);
        try { await Task.Delay(firstInterval, _clock, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_options.Enabled
                    && _auth.State is { Status: AuthStatus.SignedIn, Server: { } server }
                    && Volatile.Read(ref _streamConnected) == 0)
                {
                    var access = await _auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                    if (!access.IsSuccess)
                    {
                        await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    var state = await _transport.GetStateAsync(new(server), access.Value, cancellationToken).ConfigureAwait(false);
                    if (!state.IsSuccess)
                    {
                        // 状态查询失败不是同步失败：只按既有退避重试，不写同步状态、不弹错误。
                        await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    attempts = 0;
                    // 查询期间连接可能已 hello 成功（hello 自己会补一次完整同步），避免重复排队。
                    if (Volatile.Read(ref _streamConnected) == 0
                        && await IsRemoteStateChangedAsync(state.Value, cancellationToken).ConfigureAwait(false))
                    {
                        RequestStreamSync(immediate: true);
                    }
                }
                else
                {
                    attempts = 0;
                }
                var interval = _streamStateInterval > TimeSpan.Zero ? _streamStateInterval : TimeSpan.FromSeconds(30);
                await Task.Delay(interval, _clock, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // 补同步是旁路：任何异常都不能终止进程内的定时与手动同步。
                await StreamBackoffAsync(attempts++, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>状态标记判定：epoch 变化或服务端 cursor 大于本地游标即视为落后。</summary>
    private async Task<bool> IsRemoteStateChangedAsync(SyncServerState state, CancellationToken cancellationToken)
    {
        var epoch = await _store.GetEpochAsync(cancellationToken).ConfigureAwait(false);
        var cursor = await _store.GetCursorAsync(cancellationToken).ConfigureAwait(false);
        // 读不到本地坐标时宁可多同步一次（安全方向），不能漏掉远端变更。
        if (!epoch.IsSuccess || !cursor.IsSuccess) return true;
        if (epoch.Value is null) return true;
        if (!string.Equals(state.Epoch, epoch.Value, StringComparison.Ordinal)) return true;
        // 游标无法解析时按落后处理（安全方向）：宁可多同步一次，也不能漏掉远端变更。
        if (!long.TryParse(state.Cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteCursor)) return true;
        return remoteCursor > cursor.Value;
    }

    /// <summary>1、2、4…30 秒指数退避，±20% 抖动；取消时立即返回。</summary>
    private async Task StreamBackoffAsync(int attempt, CancellationToken cancellationToken)
    {
        var seconds = Math.Min(1L << Math.Min(attempt, 5), 30L);
        var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(seconds * 1000 * jitter), _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 停止/登出打断退避属于正常路径。
        }
    }

    /// <summary>把一次同步请求排进队列：合并相邻请求，防抖 500ms；同步期间的新请求在结束后补跑一轮。</summary>
    private void RequestStreamSync(bool immediate) => _streamSyncQueue.Writer.TryWrite(immediate);

    private async Task StreamSyncLoopAsync(CancellationToken cancellationToken)
    {
        var reader = _streamSyncQueue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var immediate = false;
                while (reader.TryRead(out var queued)) immediate |= queued;
                if (!immediate)
                {
                    // 500ms 防抖：期间到达的变更合并进这一轮，只触发一次同步。
                    await Task.Delay(TimeSpan.FromMilliseconds(500), _clock, cancellationToken).ConfigureAwait(false);
                    while (reader.TryRead(out var queued)) immediate |= queued;
                }
                if (cancellationToken.IsCancellationRequested) return;
                try
                {
                    await _api.SynchronizeAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // 实时触发失败不影响既有定时与手动同步；失败状态已由同步层记录。
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void WakeStream() => _streamWake.Release();

    private void CancelStreamSession()
    {
        try { _streamSession?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    private async Task WaitForStreamWakeAsync(CancellationToken cancellationToken)
    {
        try { await _streamWake.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private static async Task IgnoreCancellationAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}