using Mosaic.Auth.Contracts;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop.SmokeTests;

public sealed class TasksConnectionStatusMapperTests
{
    [Theory]
    [InlineData(TransportErrorCodes.NetworkUnavailable, TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData(TransportErrorCodes.AuthNetworkUnavailable, TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData("network.unavailable", TasksConnectionFailureReason.NetworkUnavailable)]
    [InlineData(TransportErrorCodes.RequestTimeout, TasksConnectionFailureReason.RequestTimeout)]
    [InlineData("request.timeout", TasksConnectionFailureReason.RequestTimeout)]
    [InlineData(TransportErrorCodes.ServerUnavailable, TasksConnectionFailureReason.ServerUnavailable)]
    [InlineData(TransportErrorCodes.ServerError, TasksConnectionFailureReason.ServerUnavailable)]
    [InlineData("server.unavailable", TasksConnectionFailureReason.ServerUnavailable)]
    [InlineData("service.unavailable", TasksConnectionFailureReason.ServerUnavailable)]
    public void Transport_failures_map_to_disconnected(string code, TasksConnectionFailureReason expected)
    {
        Assert.Equal(expected, TasksConnectionStatusMapper.Classify(code));
        var status = TasksConnectionStatusMapper.Evaluate(true, code, null);
        Assert.True(status.IsDisconnected);
        Assert.Equal(expected, status.Reason);
    }

    [Theory]
    [InlineData(SyncErrorCodes.Conflict)]
    [InlineData("sync.attachment_quota_exceeded")]
    [InlineData(AuthErrorCodes.TokenInvalid)]
    [InlineData("TOKEN_EXPIRED")]
    [InlineData(ErrorCodes.Canceled)]
    [InlineData(AuthErrorCodes.ServerUntrusted)]
    [InlineData("AUTH_TIMEOUT")]
    public void Non_transport_failures_stay_connected(string code)
    {
        Assert.Null(TasksConnectionStatusMapper.Classify(code));
        Assert.False(TasksConnectionStatusMapper.Evaluate(true, code, null).IsDisconnected);
    }

    [Fact]
    public void Signed_out_and_successful_status_are_connected()
    {
        var lastSuccess = DateTimeOffset.UtcNow.AddMinutes(-5);
        Assert.False(TasksConnectionStatusMapper.Evaluate(false, TransportErrorCodes.NetworkUnavailable, lastSuccess).IsDisconnected);
        var success = TasksConnectionStatusMapper.Evaluate(true, null, lastSuccess);
        Assert.False(success.IsDisconnected);
        Assert.Equal(lastSuccess, success.LastSuccessAtUtc);
        Assert.False(TasksConnectionStatusMapper.Evaluate(true, "", lastSuccess).IsDisconnected);
    }

    [Theory]
    [InlineData(false, TransportErrorCodes.NetworkUnavailable, false)]
    [InlineData(true, TransportErrorCodes.NetworkUnavailable, true)]
    [InlineData(true, TransportErrorCodes.RequestTimeout, true)]
    [InlineData(true, TransportErrorCodes.ServerUnavailable, true)]
    [InlineData(true, null, false)]
    public void Evaluate_combines_sign_in_gate_and_transport_errors(bool signedIn, string? code, bool expected)
    {
        Assert.Equal(expected, TasksConnectionStatusMapper.Evaluate(signedIn, code, null).IsDisconnected);
    }

    [Fact]
    public void Transport_contracts_alias_the_core_codes()
    {
        Assert.Equal(TransportErrorCodes.NetworkUnavailable, SyncErrorCodes.NetworkUnavailable);
        Assert.Equal(TransportErrorCodes.RequestTimeout, SyncErrorCodes.RequestTimeout);
        Assert.Equal(TransportErrorCodes.ServerUnavailable, SyncErrorCodes.ServerUnavailable);
        Assert.Equal(TransportErrorCodes.AuthNetworkUnavailable, AuthErrorCodes.NetworkUnavailable);
        Assert.Equal(TransportErrorCodes.ServerError, AuthErrorCodes.ServerError);
    }
}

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

public sealed class SyncConnectionStatusSourceTests
{
    [Fact]
    public async Task Accessor_failure_is_reported_and_keeps_last_status()
    {
        var sink = new Sink();
        using var source = new SyncConnectionStatusSource(
            () => throw new InvalidOperationException("auth not assembled"),
            () => null,
            sink);

        await source.RefreshAsync();

        var report = Assert.Single(sink.Reports);
        Assert.Equal("desktop.connection.attach", report.CorrelationId);
        Assert.IsType<InvalidOperationException>(report.Exception);
        Assert.False(source.Current.IsDisconnected);
    }

    [Fact]
    public async Task Failing_diagnostic_sink_does_not_break_refresh()
    {
        using var source = new SyncConnectionStatusSource(
            () => throw new InvalidOperationException("auth not assembled"),
            () => null,
            new Sink { Throws = true });

        await source.RefreshAsync();

        Assert.False(source.Current.IsDisconnected);
    }

    private sealed class Sink : IDiagnosticSink
    {
        internal List<(string CorrelationId, Exception Exception)> Reports { get; } = [];
        internal bool Throws { get; init; }

        public void Report(string correlationId, Exception exception)
        {
            if (Throws) throw new InvalidOperationException("diagnostics down");
            Reports.Add((correlationId, exception));
        }
    }
}
