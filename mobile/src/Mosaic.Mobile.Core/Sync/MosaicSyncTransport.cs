using Mosaic.Mobile.Core.Api;
using Mosaic.Mobile.Core.Auth;
using Mosaic.Mobile.Wire;

namespace Mosaic.Mobile.Core.Sync;

public interface IMosaicSyncTransport
{
    Task<SyncTransportResult<SyncCapabilitiesDto>> CapabilitiesAsync(CancellationToken cancellationToken);
    Task<SyncTransportResult<ChangePushResponseDto>> PushAsync(CommandMaterialization command, CommandDispatchStage stage, CancellationToken cancellationToken);
    Task<SyncTransportResult<CommandLookupDto>> GetCommandAsync(string operationId, CancellationToken cancellationToken);
    Task<SyncTransportResult<ItemLookupDto>> GetItemAsync(string kind, string key, CancellationToken cancellationToken);
    Task<SyncTransportResult<SyncChangePageDto>> PullAsync(string deviceId, string cursor, string? epoch, CancellationToken cancellationToken);
    Task<SyncTransportResult<SnapshotV2Dto>> CreateV2SnapshotAsync(string deviceId, CancellationToken cancellationToken);
    Task<SyncTransportResult<SnapshotV2Dto>> LatestV2SnapshotAsync(CancellationToken cancellationToken);
    Task<SyncTransportResult<SnapshotV2Dto>> DownloadV2SnapshotAsync(string snapshotId, CancellationToken cancellationToken);
    Task<SyncTransportResult<byte[]>> DownloadAttachmentAsync(string attachmentId, long maxBytes, CancellationToken cancellationToken);
}

public enum SyncTransportFailure
{
    None,
    NotSent,
    SentUnknown,
    Cancelled,
    SessionExpired,
    RateLimited,
    Conflict,
    IdempotencyMismatch,
    Rejected,
    CapabilityUnsupported,
    CursorInvalid,
    Protocol,
}

public sealed record SyncTransportResult<T>(
    T? Value,
    SyncTransportFailure Failure,
    int StatusCode,
    string? ErrorCode,
    WireError? Error,
    TimeSpan? RetryAfter = null)
{
    public bool IsSuccess => Failure == SyncTransportFailure.None && Value is not null;
}

/// <summary>v2-only transport. Response-loss and malformed success responses stay Unknown.</summary>
public sealed class MosaicSyncTransport(IMosaicApi api, IAccessTokenSource tokens) : IMosaicSyncTransport
{
    public async Task<SyncTransportResult<SyncCapabilitiesDto>> CapabilitiesAsync(CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<SyncCapabilitiesDto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api.GetAsync<SyncCapabilitiesDto>("v1/sync/capabilities", token, cancellationToken).ConfigureAwait(false);
        var result = await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && (response.Value!.Protocol != 2 || response.Value.MinClientProtocol > 2
            || response.Value.MigrationState is not ("ready" or "v2") || response.Value.Features is null
            || !response.Value.Features.Contains("commands") || !response.Value.Features.Contains("reconcile")))
        {
            return Failed<SyncCapabilitiesDto>(SyncTransportFailure.CapabilityUnsupported, response.StatusCode, "sync.capability_unsupported");
        }

        if (response.StatusCode is 404 or 405)
        {
            return Failed<SyncCapabilitiesDto>(SyncTransportFailure.CapabilityUnsupported, response.StatusCode, "sync.capability_unsupported");
        }

        return result;
    }

    public async Task<SyncTransportResult<ChangePushResponseDto>> PushAsync(
        CommandMaterialization command,
        CommandDispatchStage stage,
        CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<ChangePushResponseDto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        // The persisted raw request, rather than a freshly serialized/replaced DTO,
        // is the only retry body. IMosaicApi receives the same immutable request.
        var response = await api.PostAsync<ChangePushResponseDto>("v1/sync/changes", command.Request, token, cancellationToken).ConfigureAwait(false);
        return await ClassifyAsync(response, stage, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<CommandLookupDto>> GetCommandAsync(string operationId, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<CommandLookupDto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api.GetAsync<CommandLookupDto>("v1/sync/commands/" + Uri.EscapeDataString(operationId), token, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == 404 && response.Error?.Code == WireErrorCodes.SyncCommandNotFound)
        {
            return new SyncTransportResult<CommandLookupDto>(new CommandLookupDto { Found = false }, SyncTransportFailure.None, 404, response.Error.Code, response.Error);
        }

        return await ClassifyAsync(response, CommandDispatchStage.Sent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<ItemLookupDto>> GetItemAsync(string kind, string key, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<ItemLookupDto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var path = "v1/sync/items/" + Uri.EscapeDataString(kind) + "/" + Uri.EscapeDataString(key);
        var response = await api.GetAsync<ItemLookupDto>(path, token, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == 404 && response.Error?.Code == WireErrorCodes.SyncItemNotFound)
        {
            return new SyncTransportResult<ItemLookupDto>(new ItemLookupDto(), SyncTransportFailure.None, 404, response.Error.Code, response.Error);
        }

        return await ClassifyAsync(response, CommandDispatchStage.Sent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<SyncChangePageDto>> PullAsync(string deviceId, string cursor, string? epoch, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<SyncChangePageDto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var path = "v1/sync/pull?deviceId=" + Uri.EscapeDataString(deviceId)
            + "&cursor=" + Uri.EscapeDataString(cursor)
            + "&limit=200";
        if (!string.IsNullOrEmpty(epoch))
        {
            path += "&epoch=" + Uri.EscapeDataString(epoch);
        }

        var response = await api.GetAsync<SyncChangePageDto>(path, token, cancellationToken).ConfigureAwait(false);
        return await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<SnapshotV2Dto>> CreateV2SnapshotAsync(string deviceId, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<SnapshotV2Dto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api.PostAsync<SnapshotV2Dto>("v1/sync/snapshots", new { deviceId }, token, cancellationToken).ConfigureAwait(false);
        return await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<SnapshotV2Dto>> LatestV2SnapshotAsync(CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<SnapshotV2Dto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api.GetAsync<SnapshotV2Dto>("v1/sync/snapshots/latest", token, cancellationToken).ConfigureAwait(false);
        return await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncTransportResult<SnapshotV2Dto>> DownloadV2SnapshotAsync(string snapshotId, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<SnapshotV2Dto>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api.GetAsync<SnapshotV2Dto>("v1/sync/snapshots/" + Uri.EscapeDataString(snapshotId), token, cancellationToken).ConfigureAwait(false);
        return await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Read-only attachment download. <paramref name="maxBytes"/> is the declared
    /// attachment size, so a body larger than the projection says is refused with
    /// 413 before it is buffered; the caller verifies size and SHA-256 again
    /// before publishing the file. A 404 means the server no longer holds it.
    /// </summary>
    public async Task<SyncTransportResult<byte[]>> DownloadAttachmentAsync(string attachmentId, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        var token = await tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return Failed<byte[]>(SyncTransportFailure.NotSent, 0, "sync.session_unavailable");
        }

        var response = await api
            .GetBytesAsync("v1/attachments/" + Uri.EscapeDataString(attachmentId), maxBytes, token, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == 404)
        {
            return Failed<byte[]>(SyncTransportFailure.Rejected, 404, response.Error?.Code ?? "attachment.not_found", response.Error);
        }

        return await ClassifyAsync(response, CommandDispatchStage.NotSent, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SyncTransportResult<T>> ClassifyAsync<T>(ApiResponse<T> response, CommandDispatchStage stage, CancellationToken cancellationToken)
    {
        if (response.IsCancelled)
        {
            return Failed<T>(stage == CommandDispatchStage.Sent ? SyncTransportFailure.SentUnknown : SyncTransportFailure.Cancelled, -1, "sync.cancelled");
        }

        if (response.IsTransportFailure)
        {
            return Failed<T>(stage == CommandDispatchStage.Sent ? SyncTransportFailure.SentUnknown : SyncTransportFailure.NotSent, 0, stage == CommandDispatchStage.Sent ? "sync.unknown" : "sync.not_sent");
        }

        var code = response.Error?.Code;
        if (response.StatusCode is 401 or 403 && IsInvalidCredential(code))
        {
            await tokens.InvalidateAsync(cancellationToken).ConfigureAwait(false);
            return Failed<T>(SyncTransportFailure.SessionExpired, response.StatusCode, code);
        }

        if (response.StatusCode == 429)
        {
            return Failed<T>(SyncTransportFailure.RateLimited, response.StatusCode, code ?? "sync.rate_limited");
        }

        if (code is WireErrorCodes.SyncProtocolRequired or WireErrorCodes.LegacyWriteUnsupported)
        {
            return Failed<T>(SyncTransportFailure.CapabilityUnsupported, response.StatusCode, code);
        }

        if (code == WireErrorCodes.SyncCursorInvalid)
        {
            return Failed<T>(SyncTransportFailure.CursorInvalid, response.StatusCode, code);
        }

        if (code == WireErrorCodes.SyncIdempotencyMismatch)
        {
            return Failed<T>(SyncTransportFailure.IdempotencyMismatch, response.StatusCode, code);
        }

        if (code is WireErrorCodes.SyncConflict or WireErrorCodes.SyncUnverifiedBase or WireErrorCodes.SyncAttachmentConflict)
        {
            return Failed<T>(SyncTransportFailure.Conflict, response.StatusCode, code, response.Error);
        }

        if (response.StatusCode is 400 or 413 or 422)
        {
            return Failed<T>(SyncTransportFailure.Rejected, response.StatusCode, code ?? "sync.rejected", response.Error);
        }

        if (!response.IsSuccess)
        {
            return Failed<T>(stage == CommandDispatchStage.Sent ? SyncTransportFailure.SentUnknown : SyncTransportFailure.NotSent, response.StatusCode, code ?? "sync.unavailable");
        }

        return response.Value is null
            ? Failed<T>(stage == CommandDispatchStage.Sent ? SyncTransportFailure.Protocol : SyncTransportFailure.NotSent, response.StatusCode, "sync.protocol")
            : new SyncTransportResult<T>(response.Value, SyncTransportFailure.None, response.StatusCode, null, null);
    }

    public static bool IsInvalidCredential(string? code) => code is
        WireErrorCodes.AuthRequired or WireErrorCodes.AuthSessionRevoked or WireErrorCodes.AuthSessionExpired or WireErrorCodes.AuthInvalidRefresh;

    private static SyncTransportResult<T> Failed<T>(SyncTransportFailure failure, int status, string? code, WireError? error = null) =>
        new(default, failure, status, code, error);
}
