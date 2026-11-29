using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Sync;

public sealed record SyncRunResult(SyncActionOutcome Outcome, string? ErrorCode, int Applied = 0, int Confirmed = 0);

/// <summary>
/// Capabilities → epoch/snapshot restore → pull, all in a bounded run. The
/// mobile client is read-only: local intents stay local and are never uploaded,
/// so the server projection is the only source of task data.
/// </summary>
public sealed class SyncCoordinator(IMosaicSyncTransport transport, TimeProvider? time = null)
{
    public const int MaxPagesPerRun = 200;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<SyncRunResult> PullReadOnlyAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projection);
        await projection.RecoverInFlightAsync(cancellationToken).ConfigureAwait(false);
        var capabilities = await transport.CapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        var failed = await MapFailureAsync(projection, null, capabilities, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        // An upgraded install may still carry optimistic rows from the removed
        // push path. A full snapshot is the only way to prove those rows are
        // server-authoritative; once applied, the local intents are discarded.
        var localIntents = await projection.ListCommandsAsync(cancellationToken).ConfigureAwait(false);
        if (localIntents.Count > 0
            || !string.Equals(capabilities.Value!.Epoch, projection.Epoch, StringComparison.Ordinal)
            || projection.Baseline is null)
        {
            var restored = await RestoreSnapshotAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
            if (restored is not null)
            {
                return restored;
            }

            if (localIntents.Count > 0)
            {
                await projection.DiscardCommandsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await projection.ApplyAuthoritativeAsync(projection.Epoch!, [], projection.Cursor, false, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }

        return await PullAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncRunResult> PullAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken)
    {
        var applied = 0;
        for (var page = 0; page < MaxPagesPerRun; page++)
        {
            var response = await transport.PullAsync(deviceId, projection.Cursor ?? "0", projection.Epoch, cancellationToken).ConfigureAwait(false);
            var failed = await MapFailureAsync(projection, null, response, deviceId, cancellationToken).ConfigureAwait(false);
            if (failed is not null)
            {
                return failed with { Applied = applied };
            }

            var value = response.Value!;
            if (value.Protocol != 2 || !string.Equals(value.Epoch, projection.Epoch, StringComparison.Ordinal)
                || value.Changes is null || value.NextCursor is null)
            {
                return new SyncRunResult(SyncActionOutcome.Unknown, "sync.protocol", applied);
            }

            var localCursor = projection.Cursor ?? "0";
            var advance = System.Numerics.BigInteger.Parse(value.NextCursor) > System.Numerics.BigInteger.Parse(localCursor);
            await projection.ApplyAuthoritativeAsync(projection.Epoch!, value.Changes.Select(AuthoritativeChange.From).ToArray(),
                advance ? value.NextCursor : localCursor, advance, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            applied += value.Changes.Count;
            if (!value.HasMore)
            {
                return new SyncRunResult(SyncActionOutcome.Completed, null, applied);
            }
        }

        return new SyncRunResult(SyncActionOutcome.Unknown, "sync.too_many_pages", applied);
    }

    private async Task<SyncRunResult?> RestoreSnapshotAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken)
    {
        var latest = await transport.CreateV2SnapshotAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var failed = await MapFailureAsync(projection, null, latest, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        var manifest = latest.Value!;
        var body = await transport.DownloadV2SnapshotAsync(manifest.SnapshotId ?? string.Empty, cancellationToken).ConfigureAwait(false);
        failed = await MapFailureAsync(projection, null, body, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        var snapshot = body.Value!;
        if (manifest.SnapshotId != snapshot.SnapshotId || manifest.ContentSha256 != snapshot.ContentSha256
            || manifest.Cursor != snapshot.Cursor || manifest.Epoch != snapshot.Epoch)
        {
            return new SyncRunResult(SyncActionOutcome.Unknown, "sync.snapshot_manifest_mismatch");
        }

        await projection.ReplaceSnapshotAsync(snapshot, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return null;
    }

    private async Task<SyncRunResult?> MapFailureAsync<T>(TaskProjection projection, CommandQueueView? queue, SyncTransportResult<T> response, string deviceId, CancellationToken cancellationToken)
    {
        switch (response.Failure)
        {
            case SyncTransportFailure.None:
                return null;
            case SyncTransportFailure.NotSent:
                return new SyncRunResult(SyncActionOutcome.Offline, response.ErrorCode ?? "sync.not_sent");
            case SyncTransportFailure.SentUnknown:
            case SyncTransportFailure.Protocol:
                if (queue?.OperationId is { } unknown)
                {
                    await projection.MarkUnknownAsync(unknown, response.ErrorCode ?? "sync.unknown", Backoff(queue.AttemptCount), cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.Unknown, response.ErrorCode ?? "sync.unknown");
            case SyncTransportFailure.Cancelled:
                return new SyncRunResult(SyncActionOutcome.Cancelled, response.ErrorCode);
            case SyncTransportFailure.SessionExpired:
                return new SyncRunResult(SyncActionOutcome.SessionExpired, response.ErrorCode);
            case SyncTransportFailure.RateLimited:
                if (queue?.OperationId is { } limited)
                {
                    await projection.MarkRateLimitedAsync(limited, Backoff(queue.AttemptCount), cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.RateLimited, response.ErrorCode);
            case SyncTransportFailure.Conflict:
                if (queue?.OperationId is { } conflict)
                {
                    var details = response.Error?.DetailsAs<SyncConflictDetailsDto>();
                    var reason = details?.Current?.Deleted == true ? "edit_delete"
                        : response.ErrorCode == WireErrorCodes.SyncAttachmentConflict ? "attachment" : "concurrent_edit";
                    await projection.MarkConflictAsync(conflict, reason, details?.Current, projection.Epoch ?? string.Empty, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.Conflict, response.ErrorCode);
            case SyncTransportFailure.IdempotencyMismatch:
                if (queue?.OperationId is { } mismatch)
                {
                    await projection.MarkBlockedAsync(mismatch, response.ErrorCode!, cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.Rejected, response.ErrorCode);
            case SyncTransportFailure.Rejected:
                if (queue?.OperationId is { } rejected)
                {
                    await projection.MarkBlockedAsync(rejected, response.ErrorCode!, cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.Rejected, response.ErrorCode);
            case SyncTransportFailure.CapabilityUnsupported:
                await projection.MarkCapabilityUnsupportedAsync(response.ErrorCode ?? "sync.capability_unsupported", cancellationToken).ConfigureAwait(false);
                return new SyncRunResult(SyncActionOutcome.CapabilityUnsupported, response.ErrorCode);
            case SyncTransportFailure.CursorInvalid:
                var restored = await RestoreSnapshotAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
                return restored ?? new SyncRunResult(SyncActionOutcome.Completed, null);
            default:
                return new SyncRunResult(SyncActionOutcome.Unknown, response.ErrorCode);
        }
    }

    private DateTimeOffset Backoff(int attempts)
    {
        var seconds = Math.Min(300, Math.Pow(2, Math.Clamp(attempts, 1, 9)));
        var jitter = Random.Shared.NextDouble() * .4 - .2;
        return _time.GetUtcNow().AddSeconds(seconds * (1 + jitter));
    }
}
