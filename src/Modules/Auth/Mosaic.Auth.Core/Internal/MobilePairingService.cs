using Mosaic.Auth.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Auth.Core.Internal;

internal sealed class MobilePairingService(
    AuthService auth,
    IMobilePairingTransport transport) : IMobilePairingApi
{
    private string? _requestKey;
    public Task<OperationResult<MobilePairingStart>> StartAsync(string? requestKey, CancellationToken cancellationToken = default) =>
        CallAsync((server, token, ct) => transport.StartAsync(server, token, requestKey ?? (_requestKey ??= PairingRequestKeys.Create()), ct), cancellationToken);

    public Task<OperationResult<MobilePairingStart>> StartAsync(CancellationToken cancellationToken = default) =>
        StartAsync(null, cancellationToken);

    public Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(string reference, CancellationToken cancellationToken = default) =>
        ValidateReference(reference)
            ? CallAsync((server, token, ct) => transport.GetStatusAsync(server, token, reference, ct), cancellationToken)
            : Invalid<MobilePairingStatusDto>();

    public Task<OperationResult> ApproveAsync(string reference, string shortCode, CancellationToken cancellationToken = default) =>
        CallAsync((server, token, ct) => transport.ApproveAsync(server, token, reference, shortCode, ct),
            ValidateReference(reference) && shortCode.Length == 6 && shortCode.All(char.IsAsciiDigit), cancellationToken);

    public async Task<OperationResult> CancelAsync(string reference, CancellationToken cancellationToken = default)
    {
        var result = await CallAsync((server, token, ct) => transport.CancelAsync(server, token, reference, ct),
            ValidateReference(reference), cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess) _requestKey = null;
        return result;
    }

    private async Task<OperationResult<T>> CallAsync<T>(
        Func<Uri, string, CancellationToken, Task<OperationResult<T>>> operation,
        CancellationToken cancellationToken)
    {
        if (auth.State.Server is not { } server || !AuthValidation.IsTrustedServer(server))
            return OperationResult<T>.Failure(new(AuthErrorCodes.ServerUntrusted, "配对需要 HTTPS 服务器。"));
        var token = await auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (!token.IsSuccess) return OperationResult<T>.Failure(token.Error!);
        var result = await operation(server, token.Value, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? result : OperationResult<T>.Failure(result.Error!);
    }

    private async Task<OperationResult> CallAsync(
        Func<Uri, string, CancellationToken, Task<OperationResult>> operation,
        bool valid,
        CancellationToken cancellationToken)
    {
        if (!valid) return OperationResult.Failure(new(ErrorCodes.InvalidRequest, "配对码或配对引用无效。"));
        if (auth.State.Server is not { } server || !AuthValidation.IsTrustedServer(server))
            return OperationResult.Failure(new(AuthErrorCodes.ServerUntrusted, "配对需要 HTTPS 服务器。"));
        var token = await auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (!token.IsSuccess) return OperationResult.Failure(token.Error!);
        return await operation(server, token.Value, cancellationToken).ConfigureAwait(false);
    }

    private static bool ValidateReference(string? reference) =>
        reference is { Length: 43 } && reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static Task<OperationResult<T>> Invalid<T>() => Task.FromResult(OperationResult<T>.Failure(
        new OperationError(ErrorCodes.InvalidRequest, "配对引用无效。")));
    private static Task<OperationResult> Invalid() => Task.FromResult(OperationResult.Failure(
        new OperationError(ErrorCodes.InvalidRequest, "配对码或配对引用无效。")));
}
