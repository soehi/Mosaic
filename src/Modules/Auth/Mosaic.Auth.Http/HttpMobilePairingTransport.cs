using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mosaic.Auth.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Auth.Http;

/// <summary>Uses the module-owned HttpClient; bearer tokens are supplied per call by Auth.Core.</summary>
public sealed class HttpMobilePairingTransport(
    HttpClient client,
    TimeProvider? clock = null,
    bool allowInsecureLoopback = false) : IMobilePairingTransport
{
    public Task<OperationResult<MobilePairingStart>> StartAsync(Uri server, string accessToken, string? requestKey, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Post, server, "start", accessToken, new { requestKey }, ReadStartAsync, ct);
    public Task<OperationResult<MobilePairingStatusDto>> GetStatusAsync(Uri server, string accessToken, string reference, CancellationToken ct = default) =>
        CallAsync(HttpMethod.Get, server, $"status?reference={System.Uri.EscapeDataString(reference)}", accessToken, null, ReadStatusAsync, ct);
    public async Task<OperationResult> ApproveAsync(Uri server, string accessToken, string reference, string shortCode, CancellationToken ct = default)
    {
        var result = await CallAsync<object?>(HttpMethod.Post, server, "approve", accessToken, new { reference, shortCode }, (_, _) => Task.FromResult<object?>(null), ct).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }
    public async Task<OperationResult> CancelAsync(Uri server, string accessToken, string reference, CancellationToken ct = default)
    {
        var result = await CallAsync<object?>(HttpMethod.Post, server, "cancel", accessToken, new { reference }, (_, _) => Task.FromResult<object?>(null), ct).ConfigureAwait(false);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.Error!);
    }

    private async Task<OperationResult<T>> CallAsync<T>(HttpMethod method, Uri server, string route, string accessToken, object? body,
        Func<HttpResponseMessage, CancellationToken, Task<T?>> parse, CancellationToken ct)
    {
        _ = clock ?? TimeProvider.System;
        if (!AuthValidation.IsTrustedServer(server) && !(allowInsecureLoopback && server.IsLoopback))
            return Fail<T>(AuthErrorCodes.ServerUntrusted, "配对需要 HTTPS 服务器。");
        using var request = new HttpRequestMessage(method, new Uri(server, "v1/mobile/pairing/" + route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var error = await ErrorBodyAsync(response, ct).ConfigureAwait(false);
                var code = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => AuthErrorCodes.TokenExpired,
                    HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => ErrorCodes.NotFound,
                    _ => error?.Code ?? ErrorCodes.InternalError,
                };
                return Fail<T>(code, error?.Message ?? "配对服务暂不可用，请稍后重试。");
            }
            var parsed = await parse(response, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
                return OperationResult<T>.Success(parsed!);
            return parsed is not null ? OperationResult<T>.Success(parsed) : Fail<T>(ErrorCodes.InternalError, "服务器返回了无效的配对响应。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TaskCanceledException) { return Fail<T>("network.timeout", "配对请求超时，请稍后重试。"); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        { return Fail<T>(AuthErrorCodes.NetworkUnavailable, "无法连接配对服务，请检查网络和服务器地址。"); }
    }

    private static async Task<MobilePairingStart?> ReadStartAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var value = await response.Content.ReadFromJsonAsync<StartWire>(ct).ConfigureAwait(false);
        return value?.Reference is { Length: 43 } && Uri.TryCreate(value.Url, UriKind.Absolute, out var url)
            && string.Equals(url.Fragment, "#" + value.Reference, StringComparison.Ordinal)
            ? new(value.Reference, url) : null;
    }
    private static async Task<MobilePairingStatusDto?> ReadStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var value = await response.Content.ReadFromJsonAsync<StatusWire>(ct).ConfigureAwait(false);
        return value?.State is not null && Enum.TryParse<MobilePairingState>(value.State, true, out var state)
            ? new(state, value.DeviceLabel, value.AppVersion) : null;
    }
    private static async Task<ErrorWire?> ErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    { try { return await response.Content.ReadFromJsonAsync<ErrorWire>(ct).ConfigureAwait(false); } catch (Exception e) when (e is JsonException or NotSupportedException or IOException) { return null; } }
    private static OperationResult<T> Fail<T>(string code, string message) => OperationResult<T>.Failure(new(code, message));
    private sealed record StartWire(string? Reference, string? Url);
    private sealed record StatusWire(string? State, string? DeviceLabel, string? AppVersion);
    private sealed record ErrorWire(string? Code, string? Message);
}
