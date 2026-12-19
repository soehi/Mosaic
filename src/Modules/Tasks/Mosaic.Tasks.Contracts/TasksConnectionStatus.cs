namespace Mosaic.Tasks.Contracts;

/// <summary>
/// 同步连接断开的原因。仅承载需要向用户提示的传输层故障；冲突、配额、令牌失效与取消不在其中。
/// </summary>
public enum TasksConnectionFailureReason
{
    NetworkUnavailable,
    RequestTimeout,
    ServerUnavailable
}

/// <summary>
/// 任务页首屏消费的中立连接状态，避免 Tasks.Wpf 依赖同步模块。
/// </summary>
public sealed record TasksConnectionStatus(
    bool IsDisconnected,
    TasksConnectionFailureReason? Reason,
    DateTimeOffset? LastSuccessAtUtc)
{
    public static TasksConnectionStatus Connected(DateTimeOffset? lastSuccessAtUtc = null) =>
        new(false, null, lastSuccessAtUtc);

    public static TasksConnectionStatus Disconnected(
        TasksConnectionFailureReason reason,
        DateTimeOffset? lastSuccessAtUtc = null) =>
        new(true, reason, lastSuccessAtUtc);
}

/// <summary>
/// 任务页读取服务器连接状态的入口。桌面装配提供实现；浮窗与既有测试可继续不注入。
/// </summary>
public interface ITasksConnectionStatus
{
    event EventHandler? Changed;

    TasksConnectionStatus Current { get; }

    /// <summary>重新读取一次当前状态，不触发同步。</summary>
    Task RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>触发一次同步刷新并重新读取状态。</summary>
    Task RetryAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 连接失败降噪：连续 5 次传输层失败才把服务器判为未连接，任何一次成功的同步尝试都会清零。
/// 同一次同步尝试会多次发布状态（运行中、完成），按 LastAttemptAtUtc 去重，只统计完成的尝试。
/// </summary>
public sealed class TasksConnectionFailureWindow
{
    public const int DefaultFailureThreshold = 5;

    private int _consecutiveFailures;
    private DateTimeOffset? _lastAttemptAtUtc;
    private bool _hasSeenAttempt;
    private TasksConnectionFailureReason? _lastFailureReason;

    public TasksConnectionFailureWindow(int failureThreshold = DefaultFailureThreshold)
    {
        if (failureThreshold < 1) throw new ArgumentOutOfRangeException(nameof(failureThreshold));
        FailureThreshold = failureThreshold;
    }

    public int FailureThreshold { get; }

    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>
    /// 处理一次同步状态快照，返回是否已达到展示阈值。attemptRunning 为真的中间快照不计数也不清零。
    /// </summary>
    public bool Observe(TasksConnectionStatus observed, bool attemptRunning, DateTimeOffset? attemptAtUtc)
    {
        if (!attemptRunning && IsNewAttempt(attemptAtUtc))
        {
            _hasSeenAttempt = true;
            _lastAttemptAtUtc = attemptAtUtc;
            if (observed.IsDisconnected)
            {
                _consecutiveFailures++;
                _lastFailureReason = observed.Reason;
            }
            else
            {
                _consecutiveFailures = 0;
                _lastFailureReason = null;
            }
        }
        return _consecutiveFailures >= FailureThreshold;
    }

    /// <summary>把原始观测状态收敛为 UI 状态：未达阈值一律视为已连接，达到阈值才保留断开与失败原因。</summary>
    public TasksConnectionStatus Present(TasksConnectionStatus observed)
    {
        if (_consecutiveFailures < FailureThreshold) return TasksConnectionStatus.Connected(observed.LastSuccessAtUtc);
        var reason = _lastFailureReason ?? observed.Reason;
        return reason is { } value
            ? TasksConnectionStatus.Disconnected(value, observed.LastSuccessAtUtc)
            : TasksConnectionStatus.Connected(observed.LastSuccessAtUtc);
    }

    /// <summary>退出登录或切换账户时清零，避免把上一个账户的失败累计到新账户。</summary>
    public void Reset()
    {
        _consecutiveFailures = 0;
        _lastFailureReason = null;
        _lastAttemptAtUtc = null;
        _hasSeenAttempt = false;
    }

    private bool IsNewAttempt(DateTimeOffset? attemptAtUtc) =>
        !_hasSeenAttempt || attemptAtUtc != _lastAttemptAtUtc;
}

/// <summary>
/// 把同步结果的错误码映射为不依赖同步模块的连接状态，便于单独验证。
/// </summary>
public static class TasksConnectionStatusMapper
{
    private static readonly HashSet<string> NetworkUnavailableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYNC_NETWORK",
        "AUTH_NETWORK_UNAVAILABLE",
        "network.unavailable"
    };

    private static readonly HashSet<string> RequestTimeoutCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYNC_TIMEOUT",
        "AUTH_TIMEOUT",
        "request.timeout"
    };

    private static readonly HashSet<string> ServerUnavailableCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYNC_SERVER_ERROR",
        "SERVER_ERROR",
        "server.unavailable",
        "service.unavailable"
    };

    /// <summary>
    /// 把登录状态、同步错误码与最近成功时间合成为连接状态。未登录时始终视为已连接，
    /// 网络不可用/请求超时/服务器不可用才显示为未连接。
    /// </summary>
    public static TasksConnectionStatus Evaluate(bool signedIn, string? lastError, DateTimeOffset? lastSuccessAtUtc)
    {
        if (!signedIn || string.IsNullOrWhiteSpace(lastError)) return TasksConnectionStatus.Connected(lastSuccessAtUtc);
        return Classify(lastError) is { } reason
            ? TasksConnectionStatus.Disconnected(reason, lastSuccessAtUtc)
            : TasksConnectionStatus.Connected(lastSuccessAtUtc);
    }

    /// <summary>
    /// 仅网络不可用、请求超时、服务器不可用视为未连接；冲突、配额、令牌失效、取消等一律忽略。
    /// </summary>
    public static TasksConnectionFailureReason? Classify(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode)) return null;
        if (NetworkUnavailableCodes.Contains(errorCode)) return TasksConnectionFailureReason.NetworkUnavailable;
        if (RequestTimeoutCodes.Contains(errorCode)) return TasksConnectionFailureReason.RequestTimeout;
        if (ServerUnavailableCodes.Contains(errorCode)) return TasksConnectionFailureReason.ServerUnavailable;
        return null;
    }
}
