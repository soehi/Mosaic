using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;

namespace Mosaic.Sync.Http;

/// <summary>camelCase v2 transport; a legacy server is rejected before any push.</summary>
public sealed class HttpSyncTransport : ISyncTransport
{
    private readonly HttpClient _client;
    public HttpSyncTransport(HttpClient? client = null) => _client = client ?? new HttpClient();

    public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token = default) =>
        SendAsync<SyncCapabilities>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/capabilities", null, token);
    public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint endpoint, string accessToken, string deviceId, SyncCommand command, CancellationToken token = default) =>
        SendAsync<SyncCommandResult>(endpoint, accessToken, HttpMethod.Post, "/v1/sync/changes", command, token);
    public Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken token = default) =>
        SendAsync<SyncReceipt>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/commands/" + Uri.EscapeDataString(operationId), null, token);
    public Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint endpoint, string accessToken, string deviceId, string after, string epoch, int limit, CancellationToken token = default) =>
        SendAsync<SyncPage>(endpoint, accessToken, HttpMethod.Get, $"/v1/sync/pull?deviceId={Uri.EscapeDataString(deviceId)}&cursor={after}&epoch={Uri.EscapeDataString(epoch)}&limit={limit}", null, token);
    public Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, CancellationToken token = default) =>
        SendAsync<SyncSnapshot>(endpoint, accessToken, HttpMethod.Post, "/v1/sync/snapshots", new { deviceId }, token);

    public Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint endpoint, string accessToken, string archiveId, CancellationToken token = default) =>
        SendAsync<SyncMigrationResult>(endpoint, accessToken, HttpMethod.Post, $"/v1/sync/migrations/legacy-backups/{Uri.EscapeDataString(archiveId)}/import", new { mode = "adopt" }, token);

    public Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, object[] items, CancellationToken token = default) =>
        SendAsync<string>(endpoint, accessToken, HttpMethod.Put, "/v1/backups", new
        {
            deviceId,
            baseSnapshotId = (string?)null,
            contentSha256 = "",
            items,
        }, token);
    public Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint endpoint, string accessToken, string snapshotId, CancellationToken token = default) =>
        SendAsync<SyncSnapshot>(endpoint, accessToken, HttpMethod.Get, "/v1/backups/" + Uri.EscapeDataString(snapshotId), null, token);

    private async Task<OperationResult<T>> SendAsync<T>(ServerEndpoint endpoint, string accessToken, HttpMethod method, string path, object? body, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(endpoint.BaseAddress, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null) request.Content = JsonContent.Create(body, options: SyncCanonicalJson.Options);
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                try
                {
                    using var error = JsonDocument.Parse(text);
                    var root = error.RootElement;
                    var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? response.StatusCode.ToString() : response.StatusCode.ToString();
                    var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "同步请求失败。" : "同步请求失败。";
                    return OperationResult<T>.Failure(new(code, message));
                }
                catch (JsonException) { return OperationResult<T>.Failure(new(response.StatusCode.ToString(), "同步服务返回了无效错误响应。")); }
            }
            if (typeof(T) == typeof(SyncCommandResult))
            {
                using var document = JsonDocument.Parse(text);
                return OperationResult<T>.Success((T)(object)document.RootElement.Deserialize<SyncCommandResult>(SyncCanonicalJson.Options)!);
            }
            if (typeof(T) == typeof(SyncReceipt) && path.Contains("/commands/", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(text);
                return OperationResult<T>.Success((T)(object)document.RootElement.GetProperty("receipt").Deserialize<SyncReceipt>(SyncCanonicalJson.Options)!);
            }
            if (typeof(T) == typeof(SyncPage))
            {
                using var document = JsonDocument.Parse(text);
                var page = new SyncPage(document.RootElement.GetProperty("changes").Deserialize<IReadOnlyList<SyncAuthoritative>>(SyncCanonicalJson.Options)!,
                    long.Parse(document.RootElement.GetProperty("nextCursor").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                    document.RootElement.GetProperty("hasMore").GetBoolean(),
                    long.Parse(document.RootElement.GetProperty("floor").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                    document.RootElement.GetProperty("epoch").GetString()!,
                    document.RootElement.TryGetProperty("snapshotId", out var sid) ? sid.GetString() : null);
                return OperationResult<T>.Success((T)(object)page);
            }
            if (typeof(T) == typeof(SyncSnapshot))
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                var content = root.TryGetProperty("content", out var c) ? c : root;
                var items = content.GetProperty("items").EnumerateArray().Select(item => new SyncAuthoritative(
                    item.GetProperty("kind").GetString()!, item.GetProperty("key").GetString()!, item.GetProperty("serverRevision").GetInt64(),
                    item.GetProperty("deleted").GetBoolean(), item.TryGetProperty("payload", out var p) ? p : null,
                    item.TryGetProperty("attachments", out var a) ? a.Deserialize<IReadOnlyList<SyncAttachmentRef>>(SyncCanonicalJson.Options)! : [],
                    item.TryGetProperty("revision", out var r) ? r.GetInt64() : item.GetProperty("serverRevision").GetInt64())).ToArray();
                var snapshot = new SyncSnapshot(content.GetProperty("snapshotId").GetString()!, content.GetProperty("sequence").GetInt64(), content.GetProperty("epoch").GetString()!, content.GetProperty("cursor").GetString()!, content.GetProperty("floor").GetString()!, items, content.GetProperty("attachments").Deserialize<IReadOnlyList<SyncAttachmentRef>>(SyncCanonicalJson.Options)!);
                return OperationResult<T>.Success((T)(object)snapshot);
            }
            return OperationResult<T>.Success(JsonSerializer.Deserialize<T>(text, SyncCanonicalJson.Options)!);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return OperationResult<T>.Failure(new(ErrorCodes.Canceled, "同步已取消。")); }
        catch (HttpRequestException e) { return OperationResult<T>.Failure(new("SYNC_NETWORK", e.Message)); }
        catch (JsonException) { return OperationResult<T>.Failure(new("SYNC_INVALID_RESPONSE", "同步服务响应无效。")); }
    }
}
