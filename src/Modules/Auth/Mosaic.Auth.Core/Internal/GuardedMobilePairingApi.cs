using Mosaic.Auth.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Auth.Core.Internal;

internal sealed class GuardedMobilePairingApi(
    IMobilePairingApi service,
    IModuleExecutionGate gate,
    IDiagnosticSink diagnostics) : IMobilePairingApi
{
    public Task<OperationResult<MobilePairingStart>> StartAsync(string? requestKey, CancellationToken cancellationToken = default) =>
        Invoke(token => service.StartAsync(requestKey, token), cancellationToken);
    public Task<OperationResult<MobilePairingStart>> StartAsync(CancellationToken cancellationToken = default) =>
        StartAsync(null, cancellationToken);
    public Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(string reference, CancellationToken cancellationToken = default) =>
        Invoke(token => service.GetStatusAsync(reference, token), cancellationToken);
    public Task<OperationResult> ApproveAsync(string reference, string shortCode, CancellationToken cancellationToken = default) =>
        Invoke(token => service.ApproveAsync(reference, shortCode, token), cancellationToken);
    public Task<OperationResult> CancelAsync(string reference, CancellationToken cancellationToken = default) =>
        Invoke(token => service.CancelAsync(reference, token), cancellationToken);

    private async Task<OperationResult<T>> Invoke<T>(Func<CancellationToken, Task<OperationResult<T>>> operation, CancellationToken cancellationToken)
    {
        using var lease = gate.TryEnter();
        if (lease is null) return OperationResult<T>.Failure(new(ErrorCodes.CapabilityUnavailable, "账号功能尚未启用或正在关闭。"));
        if (cancellationToken.IsCancellationRequested) return OperationResult<T>.Failure(new(ErrorCodes.Canceled, "操作已取消。"));
        try { return await operation(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return OperationResult<T>.Failure(new(ErrorCodes.Canceled, "操作已取消。")); }
        catch (Exception exception)
        {
            var id = Guid.NewGuid().ToString("N");
            diagnostics.Report(id, exception);
            return OperationResult<T>.Failure(new(ErrorCodes.InternalError, "操作未完成，请重试。", CorrelationId: id));
        }
    }

    private async Task<OperationResult> Invoke(Func<CancellationToken, Task<OperationResult>> operation, CancellationToken cancellationToken)
    {
        var result = await Invoke<object?>(async token =>
        {
            var inner = await operation(token).ConfigureAwait(false);
            return inner.IsSuccess ? OperationResult<object?>.Success(null) : OperationResult<object?>.Failure(inner.Error!);
        }, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }
}
