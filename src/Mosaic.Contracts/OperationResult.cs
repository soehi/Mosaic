namespace Mosaic.Contracts;

public sealed record OperationError(
    string Code,
    string Message,
    string? Field = null,
    string? CorrelationId = null,
    string? MessageKey = null);

public static class ErrorCodes
{
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string NotFound = "TASK_NOT_FOUND";
    public const string Conflict = "CONFLICT";
    public const string StorageUnavailable = "STORAGE_UNAVAILABLE";
    public const string CapabilityUnavailable = "CAPABILITY_UNAVAILABLE";
    public const string Canceled = "CANCELED";
    public const string InternalError = "INTERNAL_ERROR";
}

/// <summary>
/// 跨模块传输层失败码的唯一来源：认证与同步模块在各自契约中引用这里的常量，
/// 任务等功能只按这些中立值做错误呈现，不再各自硬编码字符串。
/// </summary>
public static class TransportErrorCodes
{
    public const string NetworkUnavailable = "SYNC_NETWORK";
    public const string RequestTimeout = "SYNC_TIMEOUT";
    public const string ServerUnavailable = "SYNC_SERVER_ERROR";
    public const string AuthNetworkUnavailable = "AUTH_NETWORK_UNAVAILABLE";
    public const string ServerError = "SERVER_ERROR";
}

public sealed class OperationResult
{
    private OperationResult(OperationError? error) => Error = error;
    public bool IsSuccess => Error is null;
    public OperationError? Error { get; }
    public static OperationResult Success() => new(null);
    public static OperationResult Failure(OperationError error) => new(error ?? throw new ArgumentNullException(nameof(error)));
}

public sealed class OperationResult<T>
{
    private readonly T? _value;
    private OperationResult(T? value, OperationError? error) { _value = value; Error = error; }
    public bool IsSuccess => Error is null;
    public OperationError? Error { get; }
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException("A failed result has no value.");
    public static OperationResult<T> Success(T value) => new(value, null);
    public static OperationResult<T> Failure(OperationError error) => new(default, error ?? throw new ArgumentNullException(nameof(error)));
}
