using Mosaic.Tasks.Contracts;

namespace Mosaic.Tasks.Contract.Tests;

public sealed class TasksConnectionFailureWindowTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset? LastSuccess = new(2026, 12, 18, 9, 30, 0, TimeSpan.Zero);

    private static TasksConnectionStatus Failure(TasksConnectionFailureReason reason = TasksConnectionFailureReason.NetworkUnavailable) =>
        TasksConnectionStatus.Disconnected(reason, LastSuccess);

    private static TasksConnectionStatus Success() => TasksConnectionStatus.Connected(LastSuccess);

    [Fact]
    public void Banner_waits_for_five_consecutive_failed_attempts()
    {
        var window = new TasksConnectionFailureWindow();

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert.False(window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(attempt)));
            Assert.Equal(attempt, window.ConsecutiveFailures);
            Assert.False(window.Present(Failure()).IsDisconnected);
        }

        Assert.True(window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(5)));
        var shown = window.Present(Failure());
        Assert.True(shown.IsDisconnected);
        Assert.Equal(TasksConnectionFailureReason.NetworkUnavailable, shown.Reason);
        Assert.Equal(LastSuccess, shown.LastSuccessAtUtc);
    }

    [Fact]
    public void Successful_attempt_resets_the_streak()
    {
        var window = new TasksConnectionFailureWindow();
        for (var attempt = 1; attempt <= 4; attempt++)
            window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(attempt));

        Assert.False(window.Observe(Success(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(5)));
        Assert.Equal(0, window.ConsecutiveFailures);
        Assert.False(window.Present(Success()).IsDisconnected);

        for (var attempt = 6; attempt <= 9; attempt++)
            Assert.False(window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(attempt)));
        Assert.Equal(4, window.ConsecutiveFailures);
        Assert.True(window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(10)));
        Assert.True(window.Present(Failure()).IsDisconnected);
    }

    [Fact]
    public void Running_snapshots_neither_count_nor_reset_and_repeats_are_deduplicated()
    {
        var window = new TasksConnectionFailureWindow();
        var firstAttempt = Start.AddMinutes(1);
        window.Observe(Failure(), attemptRunning: false, attemptAtUtc: firstAttempt);

        // 新一轮同步开始：LastError 清空、IsRunning=true，此时不能把累计失败清零。
        Assert.False(window.Observe(TasksConnectionStatus.Connected(), attemptRunning: true, attemptAtUtc: Start.AddMinutes(2)));
        Assert.Equal(1, window.ConsecutiveFailures);

        // 同一轮完成的重复快照只计一次。
        var secondAttempt = Start.AddMinutes(2);
        window.Observe(Failure(), attemptRunning: false, attemptAtUtc: secondAttempt);
        window.Observe(Failure(), attemptRunning: false, attemptAtUtc: secondAttempt);
        Assert.Equal(2, window.ConsecutiveFailures);
    }

    [Fact]
    public void Non_transport_error_resets_the_streak()
    {
        var window = new TasksConnectionFailureWindow();
        for (var attempt = 1; attempt <= 4; attempt++)
            window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(attempt));

        // 冲突/配额等非传输层错误说明连接本身是通的。
        var conflict = TasksConnectionStatusMapper.Evaluate(true, "SYNC_CONFLICT", LastSuccess);
        Assert.False(window.Observe(conflict, attemptRunning: false, attemptAtUtc: Start.AddMinutes(5)));
        Assert.Equal(0, window.ConsecutiveFailures);
    }

    [Fact]
    public void Present_keeps_the_visible_reason_and_latest_last_success()
    {
        var window = new TasksConnectionFailureWindow(failureThreshold: 2);
        window.Observe(Failure(TasksConnectionFailureReason.NetworkUnavailable), false, Start.AddMinutes(1));
        window.Observe(Failure(TasksConnectionFailureReason.RequestTimeout), false, Start.AddMinutes(2));

        var shown = window.Present(TasksConnectionStatus.Disconnected(TasksConnectionFailureReason.ServerUnavailable, LastSuccess));
        Assert.True(shown.IsDisconnected);
        Assert.Equal(TasksConnectionFailureReason.RequestTimeout, shown.Reason);
        Assert.Equal(LastSuccess, shown.LastSuccessAtUtc);
    }

    [Fact]
    public void Reset_clears_the_streak_for_account_switches()
    {
        var window = new TasksConnectionFailureWindow();
        for (var attempt = 1; attempt <= 4; attempt++)
            window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(attempt));

        window.Reset();

        Assert.Equal(0, window.ConsecutiveFailures);
        Assert.False(window.Present(Failure()).IsDisconnected);
        Assert.False(window.Observe(Failure(), attemptRunning: false, attemptAtUtc: Start.AddMinutes(5)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Threshold_must_be_positive(int threshold)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TasksConnectionFailureWindow(threshold));
    }
}
