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
