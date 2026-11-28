using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Projection;

namespace Mosaic.Mobile.Core.Sync;

public enum PullOutcome { Completed, SessionExpired, Offline, NeedsSnapshot, Error, Cancelled, Protocol }
public sealed record PullResult(PullOutcome Outcome, int Applied, string? ErrorCode)
{
    public bool IsCompleted => Outcome == PullOutcome.Completed;
}

/// <summary>Compatibility facade; the implementation is the shared v2 coordinator.</summary>
public sealed class IncrementalSyncService
{
    public const int PageSize = 200;

    public async Task<PullResult> RunAsync(IMosaicApi api, TaskProjection projection, string? accessToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return new PullResult(PullOutcome.SessionExpired, 0, "auth.required");
        }

        var transport = new MosaicSyncTransport(api, new StaticAccessTokenSource(accessToken));
        if (projection.Epoch is null)
        {
            var capabilities = await transport.CapabilitiesAsync(cancellationToken).ConfigureAwait(false);
            if (capabilities.IsSuccess && capabilities.Value?.Epoch is { } epoch)
            {
                await projection.ApplyAuthoritativeAsync(epoch, [], null, false, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            var result = await new SyncCoordinator(transport).PullAsync(projection, "legacy-mobile", cancellationToken).ConfigureAwait(false);
            return new PullResult(result.Outcome switch
            {
                SyncActionOutcome.Completed => PullOutcome.Completed,
                SyncActionOutcome.SessionExpired => PullOutcome.SessionExpired,
                SyncActionOutcome.Offline => PullOutcome.Offline,
                SyncActionOutcome.NeedsSnapshot => PullOutcome.NeedsSnapshot,
                SyncActionOutcome.Cancelled => PullOutcome.Cancelled,
                _ => PullOutcome.Protocol,
            }, result.Applied, result.ErrorCode);
        }
        catch (InvalidOperationException)
        {
            return new PullResult(PullOutcome.Protocol, 0, "sync.protocol");
        }
    }

    private sealed class StaticAccessTokenSource(string token) : Auth.IAccessTokenSource
    {
        public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(token);
        public Task InvalidateAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
