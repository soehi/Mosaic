using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Projection;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Sync;

public sealed record SyncRunResult(SyncActionOutcome Outcome, string? ErrorCode, int Applied = 0, int Confirmed = 0);

/// <summary>
/// Capabilities → epoch/snapshot recovery → push → pull, all in a bounded run.
/// The phone may complete or archive a task; that intent is persisted before any
/// network work and survives snapshot rebuilds and process death. Reads still
/// converge on the server projection. <see cref="PullReadOnlyAsync"/> remains for
/// callers that only need the pull half.
/// </summary>
public sealed class SyncCoordinator(IMosaicSyncTransport transport, TimeProvider? time = null)
{
    public const int MaxCommandsPerRun = 100;
    public const int MaxPagesPerRun = 200;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<SyncRunResult> SynchronizeAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(projection);
        await projection.RecoverInFlightAsync(cancellationToken).ConfigureAwait(false);
        var capabilities = await transport.CapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        var failed = await MapFailureAsync(projection, null, capabilities, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        if (!string.Equals(capabilities.Value!.Epoch, projection.Epoch, StringComparison.Ordinal)
            || projection.Baseline is null)
        {
            var restored = await RestoreSnapshotAsync(projection, deviceId, cancellationToken, preserveIntents: true).ConfigureAwait(false);
            if (restored is not null)
            {
                return restored;
            }
        }
        else
        {
            await projection.ApplyAuthoritativeAsync(projection.Epoch!, [], projection.Cursor, false, _time.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
        }

        var confirmed = 0;
        for (var attempted = 0; attempted < MaxCommandsPerRun; attempted++)
        {
            var queue = (await projection.ListCommandsAsync(cancellationToken).ConfigureAwait(false))
                .Where(entry => entry.State is "pending" or "ready" or "unknown" or "in_flight")
                .OrderBy(entry => entry.ClientRevision)
                .ThenBy(entry => entry.ItemKey, StringComparer.Ordinal)
                .FirstOrDefault();
            if (queue is null)
            {
                break;
            }

            if (queue.State is "unknown" or "in_flight")
            {
                var reconciled = await ReconcileUnknownAsync(projection, queue, deviceId, cancellationToken).ConfigureAwait(false);
                if (reconciled is not null)
                {
                    return reconciled;
                }

                var after = await projection.GetQueueAsync(Guid.Parse(queue.ItemKey), cancellationToken).ConfigureAwait(false);
                if (after?.State is "conflict" or "blocked")
                {
                    return new SyncRunResult(SyncActionOutcome.Conflict, after.LastErrorCode);
                }
                continue;
            }

            CommandMaterialization command;
            try
            {
                command = await projection.MaterializeNextAsync(deviceId, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception) when (exception.Message.StartsWith("sync.", StringComparison.Ordinal))
            {
                if (exception.Message == "sync.no_ready_command")
                {
                    break;
                }

                continue;
            }

            await projection.MarkDispatchAsync(command.OperationId, CommandDispatchStage.Sent, cancellationToken).ConfigureAwait(false);
            var pushed = await transport.PushAsync(command, CommandDispatchStage.Sent, cancellationToken).ConfigureAwait(false);
            var queueForPush = await projection.GetQueueAsync(Guid.Parse(command.Request.Key), cancellationToken).ConfigureAwait(false);
            var failedPush = await MapFailureAsync(projection, queueForPush, pushed, deviceId, cancellationToken).ConfigureAwait(false);
            if (failedPush is not null)
            {
                return failedPush with { Confirmed = confirmed };
            }

            IReadOnlyList<AuthoritativeChange> changes;
            try
            {
                changes = ValidatePush(command, pushed.Value!, projection.Epoch!);
            }
            catch (InvalidOperationException exception) when (exception.Message.StartsWith("sync.", StringComparison.Ordinal))
            {
                if (queueForPush?.OperationId is { } unknown)
                {
                    await projection.MarkUnknownAsync(unknown, exception.Message, Backoff(queueForPush.AttemptCount), cancellationToken).ConfigureAwait(false);
                }
                return new SyncRunResult(SyncActionOutcome.Unknown, exception.Message, Confirmed: confirmed);
            }

            await projection.ConfirmCommandAsync(command.OperationId, command.RequestSha256, projection.Epoch!,
                changes, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            confirmed++;
        }

        var pulled = await PullAsync(projection, deviceId, cancellationToken, preserveIntents: true).ConfigureAwait(false);
        if (pulled.Outcome == SyncActionOutcome.Completed
            && (await projection.ListCommandsAsync(cancellationToken).ConfigureAwait(false))
                .Any(entry => entry.State is "pending" or "ready" or "unknown" or "in_flight"))
        {
            return pulled with { Outcome = SyncActionOutcome.Queued, Confirmed = confirmed };
        }
        return pulled with { Confirmed = confirmed };
    }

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
            await projection.ApplyAuthoritativeAsync(projection.Epoch!, [], projection.Cursor, false, _time.GetUtcNow(), cancellationToken)
                .ConfigureAwait(false);
        }

        return await PullAsync(projection, deviceId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncRunResult> PullAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken,
        bool preserveIntents = false)
    {
        var applied = 0;
        for (var page = 0; page < MaxPagesPerRun; page++)
        {
            var response = await transport.PullAsync(deviceId, projection.Cursor ?? "0", projection.Epoch, cancellationToken).ConfigureAwait(false);
            if (response.Failure == SyncTransportFailure.CursorInvalid)
            {
                var restored = await RestoreSnapshotAsync(projection, deviceId, cancellationToken, preserveIntents).ConfigureAwait(false);
                return restored ?? new SyncRunResult(SyncActionOutcome.Completed, null, applied);
            }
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

    private async Task<SyncRunResult?> ReconcileUnknownAsync(
        TaskProjection projection,
        CommandQueueView queue,
        string deviceId,
        CancellationToken cancellationToken)
    {
        if (queue.OperationId is null || queue.RequestSha256 is null)
        {
            await projection.MarkBlockedAsync(queue.OperationId ?? queue.ItemKey, "sync.request_missing", cancellationToken).ConfigureAwait(false);
            return new SyncRunResult(SyncActionOutcome.Rejected, "sync.request_missing");
        }

        var lookup = await transport.GetCommandAsync(queue.OperationId, cancellationToken).ConfigureAwait(false);
        var failed = await MapFailureAsync(projection, queue, lookup, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        if (lookup.Value!.Found && lookup.Value.Receipt is { } receipt)
        {
            if (!string.Equals(receipt.RequestSha256, queue.RequestSha256, StringComparison.Ordinal))
            {
                // A receipt exists for this operation id but describes a different
                // request body. Converging would trust a stale/foreign write, so
                // record a conflict instead of letting ValidatePush throw an
                // uncaught sync.receipt_invalid out of the sync run.
                await projection.MarkConflictAsync(queue.OperationId, "receipt_digest_mismatch", null,
                    projection.Epoch ?? string.Empty, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                return null;
            }

            var request = WireJson.Deserialize<ChangePushRequestDto>(queue.RequestJson!)!;
            var response = lookup.Value.Response ?? new ChangePushResponseDto
            {
                Protocol = 2,
                Outcome = receipt.Outcome,
                Receipt = receipt,
                Change = receipt.Change,
                Changes = receipt.Changes ?? (receipt.Change is null ? null : [receipt.Change]),
                AckCursor = receipt.AckCursor,
                Epoch = lookup.Value.Epoch ?? projection.Epoch,
                Replayed = true,
            };
            var changes = ValidatePush(new CommandMaterialization(queue.OperationId, request, queue.RequestJson!, queue.RequestSha256), response, projection.Epoch!);
            await projection.ConfirmCommandAsync(queue.OperationId, queue.RequestSha256, projection.Epoch!, changes, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            return null;
        }

        var item = await transport.GetItemAsync(SyncKinds.Task, queue.ItemKey, cancellationToken).ConfigureAwait(false);
        failed = await MapFailureAsync(projection, queue, item, deviceId, cancellationToken).ConfigureAwait(false);
        if (failed is not null)
        {
            return failed;
        }

        var current = item.Value?.Item;
        if (current is not null && string.Equals(current.OriginOperationId, queue.OperationId, StringComparison.Ordinal))
        {
            var request = WireJson.Deserialize<ChangePushRequestDto>(queue.RequestJson!)!;
            if (current.Payload is not null
                && string.Equals(CanonicalJsonV2.Sha256Hex(CanonicalJsonV2.Serialize(request.Payload!.Value)),
                    CanonicalJsonV2.Sha256Hex(CanonicalJsonV2.Serialize(current.Payload.Value)), StringComparison.Ordinal))
            {
                // Observed origin+payload is a local confirmation only; no server receipt is fabricated.
                await projection.ConfirmCommandAsync(queue.OperationId, queue.RequestSha256, projection.Epoch!,
                    [AuthoritativeChange.From(current)], _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
        }

        // The command lookup returned no receipt (command_not_found / 404). Do not
        // park the row as unknown forever: return the same immutable operation to
        // ready with the caller's backoff so the next attempt re-sends the exact
        // operation_id, request_json and request_sha256 already prepared here.
        await projection.ReturnUnknownToReadyAsync(queue.OperationId, Backoff(queue.AttemptCount), cancellationToken).ConfigureAwait(false);
        return null;
    }

    private async Task<SyncRunResult?> RestoreSnapshotAsync(TaskProjection projection, string deviceId, CancellationToken cancellationToken,
        bool preserveIntents = false)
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

        await projection.ReplaceSnapshotAsync(snapshot, _time.GetUtcNow(), cancellationToken, preserveIntents).ConfigureAwait(false);
        return null;
    }

    private IReadOnlyList<AuthoritativeChange> ValidatePush(CommandMaterialization command, ChangePushResponseDto response, string epoch)
    {
        if (response.Protocol != 2 || response.Receipt is null || response.Epoch != epoch
            || response.AckCursor is null || response.Changes is null || response.Receipt.OperationId != command.OperationId
            || response.Receipt.RequestSha256 != command.RequestSha256 || response.Receipt.Outcome != "applied"
            || response.Receipt.AckCursor != response.AckCursor || response.Receipt.Cursor != response.AckCursor)
        {
            throw new InvalidOperationException("sync.receipt_invalid");
        }

        if (response.Changes.Count == 0)
        {
            var current = response.Change ?? response.Receipt.Change;
            if (current is null || current.Kind != SyncKinds.Task || current.Key != command.Request.Key
                || current.ServerRevision != response.Receipt.ServerRevision || current.ServerRevision != command.Request.BaseServerRevision
                || current.Deleted != command.Request.Deleted || (!current.Deleted && current.Payload is null))
                throw new InvalidOperationException("sync.receipt_task_mismatch");
            return [AuthoritativeChange.From(current)];
        }

        var task = response.Changes.LastOrDefault(change => change.Kind == SyncKinds.Task && change.Key == command.Request.Key);
        if (task is null || task.ServerRevision != response.Receipt.ServerRevision
            || task.Payload?.GetRawText() is not { } payload
            || CanonicalJsonV2.Sha256Hex(CanonicalJsonV2.Serialize(task.Payload.Value))
                != CanonicalJsonV2.Sha256Hex(CanonicalJsonV2.Serialize(command.Request.Payload!.Value)))
        {
            throw new InvalidOperationException("sync.receipt_task_mismatch");
        }

        return response.Changes.Select(AuthoritativeChange.From).ToArray();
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
