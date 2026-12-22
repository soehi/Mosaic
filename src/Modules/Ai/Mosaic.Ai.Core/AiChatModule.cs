using System.Net.Http;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Settings.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Ai.Core;

public sealed record AiChatDependencies(
    ISettingsApi Settings,
    IDiagnosticSink Diagnostics,
    HttpMessageHandler? Handler = null,
    TimeSpan? Timeout = null,
    ITasksApi? Tasks = null);

/// <summary>
/// AI 聊天核心：从宿主设置读取 AI API 地址、密钥、模型与系统提示词，向 OpenAI 兼容的
/// <c>chat/completions</c> 端点发送对话并解析回复。密钥为空时省略 Authorization 头，便于连接本地模型服务。
/// </summary>
public sealed partial class AiChatModule(AiChatDependencies dependencies) : IModuleActivation, IAiChatApi, IAiImportApi
{
    private const int DetailMaxCharacters = 240;

    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly HttpClient _http = new(dependencies.Handler ?? new SocketsHttpHandler(), disposeHandler: true)
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly TimeSpan _timeout = dependencies.Timeout ?? TimeSpan.FromSeconds(90);
    private bool _disposed;

    public static ModuleManifest Definition { get; } = new(
        "ai-core",
        [new("ai.chat", 1), new("ai.import", 1)],
        [new("settings.api", 1)],
        "Owns AI provider access: reads AI API settings and sends chat completion requests.");

    public ModuleManifest Manifest => Definition;

    public Task ActivateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task StopAsync() => Task.CompletedTask;

    /// <summary>读取图片输入开关与上下文长度；缺省或非法的值回退到 <see cref="AiChatOptions.Default"/>。</summary>
    public async Task<OperationResult<AiChatOptions>> GetOptionsAsync(CancellationToken cancellationToken = default)
    {
        var result = await dependencies.Settings.GetValuesAsync(cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return OperationResult<AiChatOptions>.Failure(result.Error!);
        var values = result.Value;
        var imageInput = values.TryGetValue(AiSettingIds.ImageInput, out var image) && image is true;
        var context = AiDefaults.ContextMessages;
        if (values.TryGetValue(AiSettingIds.ContextMessages, out var raw) && int.TryParse(raw?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            context = Math.Clamp(parsed, 1, 100);
        return OperationResult<AiChatOptions>.Success(new AiChatOptions(imageInput, context));
    }

    public async Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await dependencies.Settings.GetValuesAsync(cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess) return OperationResult<AiChatConfiguration>.Failure(result.Error!);
            var values = result.Value;
            return OperationResult<AiChatConfiguration>.Success(new AiChatConfiguration(
                ReadStored(values, AiSettingIds.BaseUrl) ?? string.Empty,
                ReadStored(values, AiSettingIds.ApiKey) ?? string.Empty,
                ReadStored(values, AiSettingIds.Model) ?? string.Empty,
                ReadStored(values, AiSettingIds.SystemPrompt) ?? AiDefaults.SystemPrompt));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult<AiChatConfiguration>.Failure(new(ErrorCodes.Canceled, "已取消。"));
        }
        catch (Exception exception)
        {
            return Failed<AiChatConfiguration>(exception);
        }
    }

    public async Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default)
    {
        var configuration = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!configuration.IsSuccess) return OperationResult<AiChatReply>.Failure(configuration.Error!);
        return await SendCoreAsync(configuration.Value, messages, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationResult<AiChatReply>> SendCoreAsync(AiChatConfiguration config, IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken)
    {
        if (!config.IsConfigured)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "尚未配置 AI API，请先打开右侧的「连接与设置」填写 API 地址与模型。"));

        var outgoing = BuildMessages(config, messages);
        if (outgoing.Count == 0 || outgoing.All(item => item.Role != AiChatRole.User))
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed, "消息不能为空。"));

        if (!TryBuildEndpoint(config.BaseUrl, out var endpoint))
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "AI API 地址无效，需要以 http:// 或 https:// 开头的完整地址。"));

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        var body = new JsonObject
        {
            ["model"] = config.Model.Trim(),
            ["stream"] = false,
            ["messages"] = new JsonArray(outgoing.Select(item => (JsonNode)new JsonObject
            {
                ["role"] = RoleName(item.Role),
                ["content"] = item.Content
            }).ToArray())
        };
        request.Content = new StringContent(body.ToJsonString(RequestOptions), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable,
                    DescribeHttpFailure((int)response.StatusCode, payload)));
            return ParseReply(payload, config.Model);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.Canceled, "已取消。"));
        }
        catch (OperationCanceledException)
        {
            return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.RequestTimeout,
                $"AI API 请求超时（{ (int)_timeout.TotalSeconds } 秒），请检查网络或稍后重试。"));
        }
        catch (HttpRequestException exception)
        {
            dependencies.Diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.NetworkUnavailable,
                "无法连接 AI API：" + Shorten(exception.Message)));
        }
        catch (Exception exception)
        {
            return Failed<AiChatReply>(exception);
        }
    }

    public Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default) =>
        TestAsync(null, null, null, cancellationToken);

    /// <summary>
    /// 使用界面上正在填写的地址、密钥与模型测试连接（未填写的项回退到已保存的配置），
    /// 因此用户不必先保存就能验证；不会写入任何设置。
    /// </summary>
    public async Task<OperationResult<AiChatReply>> TestAsync(string? baseUrl, string? apiKey, string? model, CancellationToken cancellationToken = default)
    {
        if ((baseUrl ?? string.Empty).Trim().Length == 0)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed, "请先填写 AI API 地址，再测试连接。"));
        var saved = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!saved.IsSuccess) return OperationResult<AiChatReply>.Failure(saved.Error!);
        var candidate = new AiChatConfiguration(
            baseUrl!.Trim(),
            apiKey ?? saved.Value.ApiKey,
            string.IsNullOrWhiteSpace(model) ? saved.Value.Model : model!.Trim(),
            saved.Value.SystemPrompt);
        if (!candidate.IsConfigured)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed, "请填写模型名称，再测试连接。"));
        var result = await SendCoreAsync(candidate, [new AiChatMessage(AiChatRole.User, AiDefaults.TestPrompt)], cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return result;
        return result.Value.Content.Length == 0
            ? OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable, "AI API 返回了空回复。"))
            : result;
    }

    /// <summary>
    /// 查询 OpenAI 兼容服务的模型列表（<c>GET /models</c>）。地址或密钥未传入时回退到已保存的配置；
    /// 返回按名称排序、去重的模型 ID，供设置页「一键获取模型」使用。
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<string>>> ListModelsAsync(string? baseUrl = null, string? apiKey = null, CancellationToken cancellationToken = default)
    {
        var address = baseUrl?.Trim();
        var key = apiKey;
        if (address is null || key is null)
        {
            var saved = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
            if (!saved.IsSuccess) return OperationResult<IReadOnlyList<string>>.Failure(saved.Error!);
            address ??= saved.Value.BaseUrl;
            key ??= saved.Value.ApiKey;
        }
        address = address?.Trim() ?? string.Empty;
        if (address.Length == 0)
            return OperationResult<IReadOnlyList<string>>.Failure(new(ErrorCodes.ValidationFailed,
                "请先填写 AI API 地址，再获取模型列表。"));
        if (!TryBuildModelsEndpoint(address, out var endpoint))
            return OperationResult<IReadOnlyList<string>>.Failure(new(ErrorCodes.ValidationFailed,
                "AI API 地址无效，需要以 http:// 或 https:// 开头的完整地址。"));

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(key))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Min(30, _timeout.TotalSeconds)));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.ServerUnavailable,
                    DescribeHttpFailure((int)response.StatusCode, payload)));
            return ParseModels(payload);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(new(ErrorCodes.Canceled, "已取消。"));
        }
        catch (OperationCanceledException)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.RequestTimeout,
                "获取模型列表超时，请检查网络或稍后重试。"));
        }
        catch (HttpRequestException exception)
        {
            dependencies.Diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.NetworkUnavailable,
                "无法连接 AI API：" + Shorten(exception.Message)));
        }
        catch (Exception exception)
        {
            return Failed<IReadOnlyList<string>>(exception);
        }
    }

    /// <summary>把基础地址转换为 <c>/models</c> 端点；已填写完整 chat/completions 地址时取同级的 models。</summary>
    internal static bool TryBuildModelsEndpoint(string baseUrl, out Uri endpoint)
    {
        endpoint = null!;
        var text = baseUrl.Trim();
        if (text.Length == 0 || !text.Contains("://", StringComparison.Ordinal)) return false;
        var trimmed = text.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        else if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            trimmed = string.Empty;
        var full = trimmed.Length == 0 ? text.TrimEnd('/') : trimmed + "/models";
        if (!Uri.TryCreate(full, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        endpoint = uri;
        return true;
    }

    private static OperationResult<IReadOnlyList<string>> ParseModels(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.ServerUnavailable,
                    "AI API 返回错误：" + Shorten(message ?? "未知错误")));
            }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.ServerUnavailable,
                    "AI API 返回的模型列表无法解析。"));
            var names = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id)) names.Add(id.Trim());
            }
            if (names.Count == 0)
                return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.ServerUnavailable,
                    "AI API 没有返回任何可用模型，请手动填写模型名称。"));
            return OperationResult<IReadOnlyList<string>>.Success(names.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        }
        catch (JsonException)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(new(TransportErrorCodes.ServerUnavailable,
                "AI API 返回的模型列表无法解析。"));
        }
    }

    internal static List<AiChatMessage> BuildMessages(AiChatConfiguration config, IReadOnlyList<AiChatMessage> messages)
    {
        var outgoing = new List<AiChatMessage>();
        var hasSystem = messages.Count > 0 && messages[0].Role == AiChatRole.System;
        if (!hasSystem && !string.IsNullOrWhiteSpace(config.SystemPrompt))
            outgoing.Add(new(AiChatRole.System, config.SystemPrompt));
        foreach (var message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            outgoing.Add(message);
        }
        return outgoing;
    }

    internal static bool TryBuildEndpoint(string baseUrl, out Uri endpoint)
    {
        endpoint = null!;
        var text = baseUrl.Trim();
        if (text.Length == 0 || !text.Contains("://", StringComparison.Ordinal)) return false;
        var trimmed = text.TrimEnd('/');
        var full = trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/chat/completions";
        if (!Uri.TryCreate(full, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        endpoint = uri;
        return true;
    }

    private static OperationResult<AiChatReply> ParseReply(string payload, string fallbackModel)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Unreadable();
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable, "AI API 返回错误：" + Shorten(message ?? "未知错误")));
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return Unreadable();
            var first = choices[0];
            if (first.ValueKind != JsonValueKind.Object || !first.TryGetProperty("message", out var messageElement) || messageElement.ValueKind != JsonValueKind.Object) return Unreadable();
            var content = ReadContent(messageElement);
            if (string.IsNullOrWhiteSpace(content))
                return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable, "AI API 返回了空回复。"));
            var model = root.TryGetProperty("model", out var modelElement) && modelElement.ValueKind == JsonValueKind.String && modelElement.GetString() is { Length: > 0 } name
                ? name : fallbackModel;
            return OperationResult<AiChatReply>.Success(new AiChatReply(content.Trim(), model));
        }
        catch (JsonException) { return Unreadable(); }
    }

    private static string? ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var builder = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(text.GetString());
            }
        }
        return builder.ToString();
    }

    private static OperationResult<AiChatReply> Unreadable() =>
        OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable,
            "AI API 返回内容无法解析为对话回复，请确认接口兼容 OpenAI chat/completions。"));

    internal static string DescribeHttpFailure(int statusCode, string payload)
    {
        var detail = ReadErrorMessage(payload);
        var suffix = detail is null ? string.Empty : "：" + Shorten(detail);
        return statusCode switch
        {
            401 or 403 => $"AI API 拒绝访问（HTTP {statusCode}），请检查 API Key{suffix}",
            404 => $"AI API 地址不存在（HTTP 404），请检查接口地址{suffix}",
            429 => $"AI API 请求过于频繁或额度不足（HTTP 429）{suffix}",
            >= 500 => $"AI API 服务异常（HTTP {statusCode}）{suffix}",
            _ => $"AI API 请求失败（HTTP {statusCode}）{suffix}"
        };
    }

    private static string? ReadErrorMessage(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    return message.GetString();
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
            }
        }
        catch (JsonException) { }
        return payload.Trim();
    }

    private static string RoleName(AiChatRole role) => role switch
    {
        AiChatRole.System => "system",
        AiChatRole.Assistant => "assistant",
        _ => "user"
    };

    // 已保存的空字符串表示用户主动清空（例如不启用系统提示词），只有缺少定义时才回退默认值。
    private const int ImportMaxCharacters = 16000;
    private const int ImportMaxTasks = 50;

    public async Task<OperationResult<AiImportPlan>> AnalyzeAsync(string path, CancellationToken cancellationToken = default)
    {
        var sourceName = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return OperationResult<AiImportPlan>.Failure(new(ErrorCodes.ValidationFailed, "找不到要导入的文件：" + path));
        if (!TaskDocumentImport.IsSupported(path))
            return OperationResult<AiImportPlan>.Failure(new(ErrorCodes.ValidationFailed, "仅支持导入 Word (.docx) 与 Markdown (.md) 文件。"));
        var configuration = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!configuration.IsSuccess) return OperationResult<AiImportPlan>.Failure(configuration.Error!);
        if (!configuration.Value.IsConfigured)
            return OperationResult<AiImportPlan>.Success(LocalPlan(path, sourceName, analyzedByAi: false));
        string content;
        try { content = TaskDocumentImport.ReadPlainText(path).Trim(); }
        catch (Exception ex) { return OperationResult<AiImportPlan>.Failure(new(ErrorCodes.ValidationFailed, "无法读取文件：" + ex.Message)); }
        if (content.Length == 0) return OperationResult<AiImportPlan>.Success(new AiImportPlan(sourceName, [], true));
        if (content.Length > ImportMaxCharacters) content = content[..ImportMaxCharacters];
        var reply = await SendAsync(
            [new AiChatMessage(AiChatRole.System, AiDefaults.ImportSystemPrompt), new AiChatMessage(AiChatRole.User, AiDefaults.ImportPrompt + "\n\n" + content)],
            cancellationToken).ConfigureAwait(false);
        if (!reply.IsSuccess) return OperationResult<AiImportPlan>.Failure(reply.Error!);
        var tasks = ParseImportTasks(reply.Value.Content);
        if (tasks is null)
            return OperationResult<AiImportPlan>.Failure(new(ErrorCodes.ValidationFailed, "AI 返回的任务列表无法解析，请重试。"));
        return OperationResult<AiImportPlan>.Success(new AiImportPlan(sourceName, tasks, true));
    }

    private static AiImportPlan LocalPlan(string path, string sourceName, bool analyzedByAi)
    {
        var document = TaskDocumentImport.Read(path, TaskImportMode.Split);
        var drafts = document.Drafts
            .Select(draft => new AiImportTask(draft.Title.Trim(), draft.Notes.Trim()))
            .Where(task => task.Title.Length > 0)
            .Take(ImportMaxTasks)
            .ToArray();
        var name = string.IsNullOrWhiteSpace(sourceName) ? document.DocumentTitle : sourceName;
        return new AiImportPlan(name, drafts, analyzedByAi);
    }

    // 模型回复可能包着代码块或说明文字：截取第一个 [ 到最后一个 ] 再解析，逐项兼容字符串或对象写法。
    private static IReadOnlyList<AiImportTask>? ParseImportTasks(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var text = content.Trim();
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start) return null;
        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var tasks = new List<AiImportTask>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                string? title = null;
                string notes = string.Empty;
                if (element.ValueKind == JsonValueKind.String) title = element.GetString();
                else if (element.ValueKind == JsonValueKind.Object)
                {
                    title = ReadString(element, "title") ?? ReadString(element, "name") ?? ReadString(element, "task");
                    notes = ReadString(element, "notes") ?? ReadString(element, "content") ?? ReadString(element, "description") ?? string.Empty;
                }
                title = title?.Trim();
                if (string.IsNullOrEmpty(title)) continue;
                tasks.Add(new AiImportTask(title, notes.Trim()));
                if (tasks.Count >= ImportMaxTasks) break;
            }
            return tasks;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadStored(IReadOnlyDictionary<string, object?> values, string id) =>
        values.TryGetValue(id, out var value) && value is string text ? text.Trim() : null;

    private static string Shorten(string text)
    {
        var single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= DetailMaxCharacters ? single : single[..DetailMaxCharacters] + "…";
    }

    private OperationResult<T> Failed<T>(Exception exception)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        try { dependencies.Diagnostics.Report(correlationId, exception); } catch { }
        return OperationResult<T>.Failure(new(ErrorCodes.InternalError, "AI 请求失败，请稍后重试。", CorrelationId: correlationId));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
