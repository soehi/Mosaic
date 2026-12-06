using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;

namespace Mosaic.Sync.Http;

/// <summary>camelCase v2 transport; a legacy server is rejected before any push.</summary>
public sealed class HttpSyncTransport : ISyncTransport, ISyncStreamClient
{
    private readonly HttpClient _client;
    private readonly SyncStreamClient _stream;
    public HttpSyncTransport(HttpClient? client = null, SyncStreamClient? stream = null)
    {
        _client = client ?? new HttpClient();
        _stream = stream ?? new SyncStreamClient();
    }

    public async Task<OperationResult<bool>> SupportsStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token = default)
    {
        var capabilities = await CapabilitiesAsync(endpoint, accessToken, token).ConfigureAwait(false);
        return capabilities.IsSuccess
            ? OperationResult<bool>.Success(capabilities.Value.Features.Contains(SyncStreamProtocol.Feature, StringComparer.Ordinal))
            : OperationResult<bool>.Failure(capabilities.Error!);
    }

    public Task<OperationResult<ISyncStreamConnection>> ConnectStreamAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token = default) =>
        _stream.ConnectAsync(endpoint, accessToken, token);

    public Task<OperationResult<SyncCapabilities>> CapabilitiesAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token = default) =>
        SendAsync<SyncCapabilities>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/capabilities", null, token);
    public Task<OperationResult<SyncCommandResult>> SendCommandAsync(ServerEndpoint endpoint, string accessToken, string deviceId, SyncCommand command, CancellationToken token = default) =>
        SendAsync<SyncCommandResult>(endpoint, accessToken, HttpMethod.Post, "/v1/sync/changes", command, token);
    public Task<OperationResult<SyncItemResponse>> GetTaskAsync(ServerEndpoint endpoint, string accessToken, Guid taskId, long? version, CancellationToken token = default)
    {
        var path = $"/v1/sync/items/task/task.{taskId:D}";
        if (version is { } number) path += "?version=" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return SendAsync<SyncItemResponse>(endpoint, accessToken, HttpMethod.Get, path, null, token);
    }

    public Task<OperationResult<SyncReceipt>> GetReceiptAsync(ServerEndpoint endpoint, string accessToken, string operationId, CancellationToken token = default) =>
        SendAsync<SyncReceipt>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/commands/" + Uri.EscapeDataString(operationId), null, token);
    public Task<OperationResult<SyncPage>> PullAsync(ServerEndpoint endpoint, string accessToken, string deviceId, string after, string epoch, int limit, CancellationToken token = default) =>
        SendAsync<SyncPage>(endpoint, accessToken, HttpMethod.Get, $"/v1/sync/pull?deviceId={Uri.EscapeDataString(deviceId)}&cursor={after}&epoch={Uri.EscapeDataString(epoch)}&limit={limit}", null, token);
    public Task<OperationResult<SyncSnapshot>> CreateSnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, CancellationToken token = default) =>
        SendAsync<SyncSnapshot>(endpoint, accessToken, HttpMethod.Post, "/v1/sync/snapshots", new { deviceId }, token);

    public async Task<OperationResult<SyncMigrationResult>> ImportLegacyAsync(ServerEndpoint endpoint, string accessToken, string archiveId, CancellationToken token = default)
    {
        var result = await SendAsync<JsonElement>(endpoint, accessToken, HttpMethod.Post, $"/v1/sync/migrations/legacy-backups/{Uri.EscapeDataString(archiveId)}/import", null, token).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<SyncMigrationResult>.Failure(result.Error!);
        var root = result.Value;
        return OperationResult<SyncMigrationResult>.Success(new(
            root.TryGetProperty("epoch", out var epoch) ? epoch.GetString() ?? "" : "",
            root.TryGetProperty("imported", out var imported) ? imported.GetInt32() : 0,
            root.TryGetProperty("conflicts", out var conflicts) ? conflicts.GetInt32() : 0,
            root.TryGetProperty("unchanged", out var unchanged) ? unchanged.GetInt32() : 0,
            root.TryGetProperty("migrationRequired", out var migrationRequired) && migrationRequired.GetBoolean()));
    }

    public async Task<OperationResult<string>> UploadLegacySnapshotAsync(ServerEndpoint endpoint, string accessToken, string deviceId, object[] items, CancellationToken token = default)
    {
        // An empty items array is a legal legacy snapshot: the server quarantines it the same
        // way and the controlled import establishes the baseline (docs/sync-recovery-plan.md §525).
        var result = await SendAsync<JsonElement>(endpoint, accessToken, HttpMethod.Put, "/v1/backups", new
        {
            deviceId,
            baseSnapshotId = (string?)null,
            contentSha256 = "",
            items,
        }, token, acceptError: errorBody =>
        {
            if (errorBody.TryGetProperty("code", out var code) && code.GetString() == "backup.legacy_write_unsupported"
                && errorBody.TryGetProperty("archiveId", out var id) && id.ValueKind == JsonValueKind.String)
                return OperationResult<JsonElement>.Success(JsonSerializer.SerializeToElement(id.GetString(), SyncCanonicalJson.Options));
            return null;
        }).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<string>.Failure(result.Error!);
        if (result.Value.ValueKind == JsonValueKind.String) return OperationResult<string>.Success(result.Value.GetString()!);
        if (result.Value.TryGetProperty("archiveId", out var archivedId) && archivedId.ValueKind == JsonValueKind.String)
            return OperationResult<string>.Success(archivedId.GetString()!);
        return OperationResult<string>.Failure(new("SYNC_INVALID_RESPONSE", "归档响应缺少 archiveId。"));
    }
    // Frozen contract: v2 snapshots are read from /v1/sync/snapshots/{id};
    // /v1/backups/{id} stays a legacy-only endpoint.
    public Task<OperationResult<SyncSnapshot>> DownloadSnapshotAsync(ServerEndpoint endpoint, string accessToken, string snapshotId, CancellationToken token = default) =>
        SendAsync<SyncSnapshot>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/snapshots/" + Uri.EscapeDataString(snapshotId), null, token);

    public async Task<OperationResult<IReadOnlyList<SyncMigrationConflict>>> GetMigrationConflictsAsync(ServerEndpoint endpoint, string accessToken, CancellationToken token = default)
    {
        var result = await SendAsync<JsonElement>(endpoint, accessToken, HttpMethod.Get, "/v1/sync/migrations/conflicts", null, token).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<IReadOnlyList<SyncMigrationConflict>>.Failure(result.Error!);
        var root = result.Value;
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return OperationResult<IReadOnlyList<SyncMigrationConflict>>.Failure(new(SyncErrorCodes.InvalidResponse, "迁移冲突响应缺少 items。"));
        try
        {
            var conflicts = items.Deserialize<IReadOnlyList<SyncMigrationConflict>>(SyncCanonicalJson.Options)!
                // JsonElement 值必须脱离其来源文档，后续读取不受其生命周期影响。
                .Select(conflict => conflict with
                {
                    LocalIntent = conflict.LocalIntent?.Clone(),
                    Current = conflict.Current is { } current ? current with { Payload = current.Payload?.Clone() } : null,
                }).ToArray();
            return OperationResult<IReadOnlyList<SyncMigrationConflict>>.Success(conflicts);
        }
        catch (JsonException) { return OperationResult<IReadOnlyList<SyncMigrationConflict>>.Failure(new(SyncErrorCodes.InvalidResponse, "迁移冲突响应无效。")); }
    }

    private async Task<OperationResult<T>> SendAsync<T>(ServerEndpoint endpoint, string accessToken, HttpMethod method, string path, object? body, CancellationToken token, Func<JsonElement, OperationResult<T>?>? acceptError = null)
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
                // 5xx（含反代返回的非 JSON 响应）一律按“结果未知”归类：请求可能已到达并提交，
                // 调用方必须用同一 operationId 查回执对账，不能直接重发。
                if ((int)response.StatusCode >= 500)
                    return OperationResult<T>.Failure(new(SyncErrorCodes.ServerUnavailable, $"同步服务暂不可用（{(int)response.StatusCode}），结果未知。"));
                try
                {
                    using var error = JsonDocument.Parse(text);
                    var root = error.RootElement;
                    var accepted = acceptError?.Invoke(root);
                    if (accepted is not null) return accepted;
                    var code = root.TryGetProperty("code", out var c) ? c.GetString() ?? response.StatusCode.ToString() : response.StatusCode.ToString();
                    var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? "同步请求失败。" : "同步请求失败。";
                    return OperationResult<T>.Failure(new(code, message));
                }
                catch (JsonException) { return OperationResult<T>.Failure(new(response.StatusCode.ToString(), "同步服务返回了无效错误响应。")); }
                catch (KeyNotFoundException) { return OperationResult<T>.Failure(new(response.StatusCode.ToString(), "同步服务错误响应缺少必要字段。")); }
            }
            try
            {
            if (typeof(T) == typeof(SyncCommandResult))
            {
                using var document = JsonDocument.Parse(text);
                return OperationResult<T>.Success((T)(object)document.RootElement.Deserialize<SyncCommandResult>(SyncCanonicalJson.Options)!);
            }
            if (typeof(T) == typeof(SyncReceipt) && path.Contains("/commands/", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(text);
                var receipt = document.RootElement.GetProperty("receipt").Deserialize<SyncReceipt>(SyncCanonicalJson.Options)!;
                // JsonElement values parsed from this document must be detached before it is disposed.
                return OperationResult<T>.Success((T)(object)(receipt with { Change = receipt.Change?.Clone(), Changes = receipt.Changes.Select(x => x.Clone()).ToArray() }));
            }
            if (typeof(T) == typeof(SyncPage))
            {
                using var document = JsonDocument.Parse(text);
                var changes = document.RootElement.GetProperty("changes").Deserialize<IReadOnlyList<SyncAuthoritative>>(SyncCanonicalJson.Options)!
                    .Select(c => c with { Payload = c.Payload?.Clone() }).ToArray();
                var page = new SyncPage(changes,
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
                    item.GetProperty("deleted").GetBoolean(), item.TryGetProperty("payload", out var p) ? p.Clone() : null,
                    item.TryGetProperty("attachments", out var a) ? a.Deserialize<IReadOnlyList<SyncAttachmentRef>>(SyncCanonicalJson.Options)! : [],
                    item.TryGetProperty("revision", out var r) ? r.GetInt64() : item.GetProperty("serverRevision").GetInt64(),
                    item.TryGetProperty("taskVersion", out var version) && version.ValueKind == JsonValueKind.Number ? version.GetInt64() : null)).ToArray();
                var attachments = content.TryGetProperty("attachments", out var atts) ? atts.Deserialize<IReadOnlyList<SyncAttachmentRef>>(SyncCanonicalJson.Options) ?? [] : [];
                var snapshot = new SyncSnapshot(
                    content.TryGetProperty("snapshotId", out var snapshotId) && snapshotId.ValueKind == JsonValueKind.String ? snapshotId.GetString()! : "",
                    content.GetProperty("sequence").GetInt64(),
                    content.TryGetProperty("epoch", out var snapshotEpoch) && snapshotEpoch.ValueKind == JsonValueKind.String ? snapshotEpoch.GetString()! : "",
                    content.GetProperty("cursor").GetString()!, content.GetProperty("floor").GetString()!, items, attachments);
                return OperationResult<T>.Success((T)(object)snapshot);
            }
            return OperationResult<T>.Success(JsonSerializer.Deserialize<T>(text, SyncCanonicalJson.Options)!);
            }
            catch (KeyNotFoundException e) { return OperationResult<T>.Failure(new("SYNC_INVALID_RESPONSE", "同步服务响应缺少必要字段：" + e.Message)); }
            catch (JsonException) { return OperationResult<T>.Failure(new("SYNC_INVALID_RESPONSE", "同步服务响应无效。")); }
            catch (FormatException) { return OperationResult<T>.Failure(new("SYNC_INVALID_RESPONSE", "同步服务响应字段格式无效。")); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return OperationResult<T>.Failure(new(ErrorCodes.Canceled, "同步已取消。")); }
        // 调用方未取消而抛出的取消异常是 HttpClient 超时：结果未知，不能当作可安全重发的失败。
        catch (OperationCanceledException) { return OperationResult<T>.Failure(new(SyncErrorCodes.RequestTimeout, "同步请求超时，结果未知。")); }
        catch (HttpRequestException e) { return OperationResult<T>.Failure(new(SyncErrorCodes.NetworkUnavailable, e.Message)); }
        catch (JsonException) { return OperationResult<T>.Failure(new(SyncErrorCodes.InvalidResponse, "同步服务响应无效。")); }
    }

    // 附件端点可能传输几十兆字节，独立于 JSON 的 30 分钟截止时间；超时同样属于“结果未知”。
    private static readonly TimeSpan AttachmentTimeout = TimeSpan.FromMinutes(30);

    public async Task<OperationResult<SyncAttachmentManifest>> GetAttachmentManifestAsync(ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync<JsonElement>(endpoint, accessToken, HttpMethod.Get, "/v1/attachments", null, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<SyncAttachmentManifest>.Failure(result.Error!);
        try
        {
            var root = result.Value;
            var items = root.GetProperty("items").EnumerateArray().Select(item => new SyncAttachmentManifestItem(
                item.GetProperty("id").GetString()!,
                item.TryGetProperty("taskId", out var taskId) && taskId.ValueKind == JsonValueKind.String ? taskId.GetString() : null,
                item.GetProperty("fileName").GetString()!,
                item.GetProperty("sizeBytes").GetInt64(),
                item.GetProperty("sha256").GetString()!.ToLowerInvariant(),
                ReadTimestamp(item, "createdAt"))).ToArray();
            return OperationResult<SyncAttachmentManifest>.Success(new(items,
                root.GetProperty("usageBytes").GetInt64(),
                root.GetProperty("quotaBytes").GetInt64(),
                root.TryGetProperty("maxBytes", out var maxBytes) ? maxBytes.GetInt64() : 0));
        }
        catch (KeyNotFoundException) { return OperationResult<SyncAttachmentManifest>.Failure(new(SyncErrorCodes.InvalidResponse, "附件清单缺少必要字段。")); }
        catch (InvalidOperationException) { return OperationResult<SyncAttachmentManifest>.Failure(new(SyncErrorCodes.InvalidResponse, "附件清单字段类型无效。")); }
    }

    public async Task<OperationResult<SyncAttachmentUploadResult>> UploadAttachmentAsync(ServerEndpoint endpoint, string accessToken, Guid attachmentId, Guid taskId,
        string fileName, string sha256, long sizeBytes, Stream content, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttachmentTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Put, AttachmentUri(endpoint, attachmentId, taskId, fileName));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.TryAddWithoutValidation("X-Mosaic-Sha256", sha256);
            request.Content = new StreamContent(content);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentLength = sizeBytes;
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return OperationResult<SyncAttachmentUploadResult>.Failure(ErrorFrom(response.StatusCode, text, "附件上传"));
            var duplicate = false;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { using var document = JsonDocument.Parse(text); duplicate = document.RootElement.TryGetProperty("duplicate", out var flag) && flag.ValueKind == JsonValueKind.True; }
                catch (JsonException) { duplicate = false; }
            }
            return OperationResult<SyncAttachmentUploadResult>.Success(new(duplicate));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return OperationResult<SyncAttachmentUploadResult>.Failure(new(ErrorCodes.Canceled, "同步已取消。")); }
        catch (OperationCanceledException) { return OperationResult<SyncAttachmentUploadResult>.Failure(new(SyncErrorCodes.RequestTimeout, "附件上传超时，结果未知。")); }
        catch (HttpRequestException e) { return OperationResult<SyncAttachmentUploadResult>.Failure(new(SyncErrorCodes.NetworkUnavailable, e.Message)); }
    }

    public async Task<OperationResult> DownloadAttachmentAsync(ServerEndpoint endpoint, string accessToken, Guid attachmentId,
        string destinationPath, string expectedSha256, long expectedSizeBytes, CancellationToken cancellationToken = default)
    {
        var part = destinationPath + ".part";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttachmentTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.BaseAddress, "/v1/attachments/" + attachmentId.ToString("D")));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return OperationResult.Failure(ErrorFrom(response.StatusCode, text, "附件下载"));
            }
            var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    total += read;
                }
                var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if ((expectedSizeBytes >= 0 && total != expectedSizeBytes) || (!string.IsNullOrEmpty(expectedSha256) && !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)))
                {
                    TryDeleteFile(part);
                    return OperationResult.Failure(new(SyncErrorCodes.InvalidResponse, "附件下载内容与清单不一致，已丢弃。"));
                }
            }
            File.Move(part, destinationPath, overwrite: true);
            return OperationResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { TryDeleteFile(part); return OperationResult.Failure(new(ErrorCodes.Canceled, "同步已取消。")); }
        catch (OperationCanceledException) { TryDeleteFile(part); return OperationResult.Failure(new(SyncErrorCodes.RequestTimeout, "附件下载超时，结果未知。")); }
        catch (HttpRequestException e) { TryDeleteFile(part); return OperationResult.Failure(new(SyncErrorCodes.NetworkUnavailable, e.Message)); }
        catch (IOException e) { TryDeleteFile(part); return OperationResult.Failure(new(SyncErrorCodes.InvalidResponse, "附件写入本地失败：" + e.Message)); }
    }

    private static Uri AttachmentUri(ServerEndpoint endpoint, Guid attachmentId, Guid taskId, string fileName) =>
        new(endpoint.BaseAddress, "/v1/attachments/" + attachmentId.ToString("D")
            + "?taskId=" + taskId.ToString("D")
            + "&fileName=" + Uri.EscapeDataString(fileName));

    private static OperationError ErrorFrom(HttpStatusCode status, string text, string operation)
    {
        if ((int)status >= 500)
            return new(SyncErrorCodes.ServerUnavailable, $"{operation}服务暂不可用（{(int)status}），结果未知。");
        try
        {
            using var error = JsonDocument.Parse(text);
            var code = error.RootElement.TryGetProperty("code", out var c) ? c.GetString() ?? status.ToString() : status.ToString();
            var message = error.RootElement.TryGetProperty("message", out var m) ? m.GetString() ?? $"{operation}失败。" : $"{operation}失败。";
            return new(code, message);
        }
        catch (JsonException) { return new(status.ToString(), $"{operation}返回了无效错误响应。"); }
    }

    private static DateTimeOffset ReadTimestamp(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.UnixEpoch;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
