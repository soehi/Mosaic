using System.Net.Http;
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

    public async Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await dependencies.Settings.GetValuesAsync(cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess) return OperationResult<AiChatConfiguration>.Failure(result.Error!);
            var values = result.Value;
            return OperationResult<AiChatConfiguration>.Success(new AiChatConfiguration(
                ReadStored(values, AiSettingIds.BaseUrl) ?? AiDefaults.BaseUrl,
                ReadStored(values, AiSettingIds.ApiKey) ?? string.Empty,
                ReadStored(values, AiSettingIds.Model) ?? AiDefaults.Model,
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
        var config = configuration.Value;
        if (!config.IsConfigured)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "尚未配置 AI API，请先在 设置 → AI 与 MCP 填写 API 地址与模型。"));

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

    public async Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendAsync([new AiChatMessage(AiChatRole.User, AiDefaults.TestPrompt)], cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return result;
        return result.Value.Content.Length == 0
            ? OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable, "AI API 返回了空回复。"))
            : result;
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
