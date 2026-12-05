using Mosaic.Contracts;

namespace Mosaic.Auth.Contracts;

public enum MobilePairingState
{
    Waiting,
    Pending,
    Approved,
    Consumed,
    Expired,
    Denied,
    Cancelled
}

public sealed record MobilePairingStart(string Reference, Uri ConnectUri);

public sealed record MobilePairingStatusDto(
    MobilePairingState State,
    string? DeviceLabel,
    string? AppVersion);

/// <summary>Desktop-side pairing operations. Implementations obtain bearer tokens from Auth.Core.</summary>
public interface IMobilePairingApi
{
    Task<OperationResult<MobilePairingStart>> StartAsync(string? requestKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<MobilePairingStart>.Failure(new(ErrorCodes.CapabilityUnavailable, "手机配对不可用。")));
    Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult<MobilePairingStatusDto>.Failure(new(ErrorCodes.CapabilityUnavailable, "手机配对不可用。")));
    Task<OperationResult> ApproveAsync(string reference, string shortCode, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Failure(new(ErrorCodes.CapabilityUnavailable, "手机配对不可用。")));
    Task<OperationResult> CancelAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(OperationResult.Success());
}

/// <summary>Authenticated wire adapter. Callers supply a token only inside the operation.</summary>
public interface IMobilePairingTransport
{
    Task<OperationResult<MobilePairingStart>> StartAsync(Uri server, string accessToken, string? requestKey, CancellationToken cancellationToken = default);
    Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(Uri server, string accessToken, string reference, CancellationToken cancellationToken = default);
    Task<OperationResult> ApproveAsync(Uri server, string accessToken, string reference, string shortCode, CancellationToken cancellationToken = default);
    Task<OperationResult> CancelAsync(Uri server, string accessToken, string reference, CancellationToken cancellationToken = default);
}
