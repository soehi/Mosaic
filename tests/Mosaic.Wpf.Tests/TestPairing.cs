using Mosaic.Auth.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Wpf.Tests;

internal sealed class TestPairing : IMobilePairingApi
{
    private static readonly string Reference = new('A', 43);

    public OperationResult<MobilePairingStart> StartResult { get; set; } =
        OperationResult<MobilePairingStart>.Success(new(Reference, new Uri("https://mosaic.test/device/mobile/connect#" + Reference)));
    public OperationResult<MobilePairingStatusDto> StatusResult { get; set; } = OperationResult<MobilePairingStatusDto>.Success(new(MobilePairingState.Waiting, null, null));
    public OperationResult ApproveResult { get; set; } = OperationResult.Success();
    public Action? OnApprove { get; set; }
    public string? ApprovedCode { get; private set; }
    public Task<OperationResult<MobilePairingStart>> StartAsync(string? requestKey, CancellationToken cancellationToken = default) => Task.FromResult(StartResult);
    public Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(string reference, CancellationToken cancellationToken = default) => Task.FromResult(StatusResult);
    public Task<OperationResult> ApproveAsync(string reference, string shortCode, CancellationToken cancellationToken = default)
    {
        ApprovedCode = shortCode;
        OnApprove?.Invoke();
        return Task.FromResult(ApproveResult);
    }
    public Task<OperationResult> CancelAsync(string reference, CancellationToken cancellationToken = default) => Task.FromResult(OperationResult.Success());
}
