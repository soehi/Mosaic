using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Ai.Core;

public sealed partial class AiChatModule
{
    private const int MaxToolRounds = 4;
    private const string ToolInstruction = "你可以调用任务工具读取或修改 Mosaic 里的任务。修改后请告诉用户改了哪些任务。";

    public async Task<OperationResult<AiChatReply>> SendStreamingAsync(IReadOnlyList<AiChatMessage> messages, Action<string> onDelta, Action<string>? onActivity = null, CancellationToken cancellationToken = default)
    {
        var configuration = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!configuration.IsSuccess) return OperationResult<AiChatReply>.Failure(configuration.Error!);
        var config = configuration.Value;
        if (!config.IsConfigured)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "尚未配置 AI API，请先在 设置 → AI 与 MCP 填写 API 地址与模型。"));
        var outgoing = BuildMessages(config, messages);
        if (outgoing.Count == 0)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed, "消息不能为空。"));
        if (!TryBuildEndpoint(config.BaseUrl, out var endpoint))
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "AI API 地址无效，需要以 http:// 或 https:// 开头的完整地址。"));

        var tools = BuildTaskTools();
        var conversation = new JsonArray();
        if (tools is not null)
            conversation.Add(new JsonObject { ["role"] = "system", ["content"] = ToolInstruction });
        foreach (var item in outgoing)
            conversation.Add(new JsonObject { ["role"] = RoleName(item.Role), ["content"] = item.Content });

        var content = new StringBuilder();
        var model = config.Model.Trim();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            for (var round = 0; round < MaxToolRounds; round++)
            {
                var body = new JsonObject
                {
                    ["model"] = config.Model.Trim(),
                    ["stream"] = true,
                    ["messages"] = conversation.DeepClone()
                };
                if (tools is not null)
                {
                    body["tools"] = tools.DeepClone();
                    body["tool_choice"] = "auto";
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body.ToJsonString(RequestOptions), Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(config.ApiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var failurePayload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable,
                        DescribeHttpFailure((int)response.StatusCode, failurePayload)));
                }
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    var reply = ParseReply(payload, config.Model);
                    if (!reply.IsSuccess) return reply;
                    if (reply.Value.Content.Length > 0)
                    {
                        content.Append(reply.Value.Content);
                        onDelta(reply.Value.Content);
                    }
                    return OperationResult<AiChatReply>.Success(new(content.ToString(), reply.Value.Model));
                }

                var toolCalls = new Dictionary<int, ToolCallBuilder>();
                var roundContent = new StringBuilder();
                await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                        if (line is null) break;
                        if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                        var data = line[5..].Trim();
                        if (data.Length == 0) continue;
                        if (data == "[DONE]") break;
                        if (ReadStreamChunk(data, roundContent, toolCalls, ref model, onDelta) is { } failed) return failed;
                    }
                }

                var roundText = roundContent.ToString();
                if (roundText.Length > 0) content.Append(roundText);
                if (toolCalls.Count == 0 || dependencies.Tasks is null)
                    return OperationResult<AiChatReply>.Success(new(content.ToString(), model));

                var ordered = toolCalls.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
                var assistantCalls = new JsonArray();
                foreach (var call in ordered)
                {
                    if (string.IsNullOrWhiteSpace(call.Id)) call.Id = "call_" + Guid.NewGuid().ToString("N")[..8];
                    assistantCalls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments.ToString() }
                    });
                }
                var assistantMessage = new JsonObject { ["role"] = "assistant", ["tool_calls"] = assistantCalls };
                if (roundText.Length > 0) assistantMessage["content"] = roundText;
                conversation.Add(assistantMessage);
                foreach (var call in ordered)
                {
                    var (activity, result) = await ExecuteToolAsync(call.Name, call.Arguments.ToString(), timeout.Token).ConfigureAwait(false);
                    if (activity.Length > 0) onActivity?.Invoke(activity);
                    conversation.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = call.Id,
                        ["content"] = result
                    });
                }
            }
            return OperationResult<AiChatReply>.Success(new(content.ToString(), model));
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

    private static OperationResult<AiChatReply>? ReadStreamChunk(string data, StringBuilder roundContent, Dictionary<int, ToolCallBuilder> toolCalls, ref string model, Action<string> onDelta)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(data); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                return OperationResult<AiChatReply>.Failure(new(TransportErrorCodes.ServerUnavailable, "AI API 返回错误：" + Shorten(message ?? "未知错误")));
            }
            if (root.TryGetProperty("model", out var modelName) && modelName.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(modelName.GetString()))
                model = modelName.GetString()!;
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return null;
            var choice = choices[0];
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) return null;
            if (delta.TryGetProperty("content", out var piece) && piece.ValueKind == JsonValueKind.String)
            {
                var text = piece.GetString() ?? string.Empty;
                if (text.Length > 0)
                {
                    roundContent.Append(text);
                    onDelta(text);
                }
            }
            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var indexElement) && indexElement.ValueKind == JsonValueKind.Number ? indexElement.GetInt32() : 0;
                    if (!toolCalls.TryGetValue(index, out var builder)) toolCalls[index] = builder = new ToolCallBuilder();
                    if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) builder.Id = id.GetString() ?? builder.Id;
                    if (call.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
                    {
                        if (function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) builder.Name += name.GetString();
                        if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.String) builder.Arguments.Append(arguments.GetString());
                    }
                }
            }
            return null;
        }
    }

    private JsonArray? BuildTaskTools()
    {
        if (dependencies.Tasks is null) return null;
        return new JsonArray(
            Tool("list_tasks", "列出 Mosaic 中的任务", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["filter"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("all", "open", "completed"), ["description"] = "任务筛选，默认 all" },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回多少条，默认 20" }
                }
            }),
            Tool("create_task", "新建任务", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["title"] = new JsonObject { ["type"] = "string", ["description"] = "任务标题" },
                    ["notes"] = new JsonObject { ["type"] = "string", ["description"] = "任务备注" }
                },
                ["required"] = new JsonArray("title")
            }),
            Tool("update_task", "修改任务标题、备注或完成状态", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "任务 Id" },
                    ["title"] = new JsonObject { ["type"] = "string" },
                    ["notes"] = new JsonObject { ["type"] = "string" },
                    ["completed"] = new JsonObject { ["type"] = "boolean" }
                },
                ["required"] = new JsonArray("id")
            }),
            Tool("delete_task", "删除任务", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string", ["description"] = "任务 Id" } },
                ["required"] = new JsonArray("id")
            }));
    }

    private static JsonObject Tool(string name, string description, JsonObject parameters) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = name, ["description"] = description, ["parameters"] = parameters }
    };

    private async Task<(string Activity, string Result)> ExecuteToolAsync(string name, string arguments, CancellationToken cancellationToken)
    {
        var tasks = dependencies.Tasks!;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            var args = document.RootElement;
            string Text(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            bool? Flag(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) ? value.GetBoolean() : null;
            int? Number(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
            switch (name)
            {
                case "list_tasks":
                {
                    var filter = Text("filter").ToLowerInvariant() switch { "open" => TaskFilter.Open, "completed" => TaskFilter.Completed, _ => TaskFilter.All };
                    var limit = Math.Clamp(Number("limit") ?? 20, 1, 50);
                    var listed = await tasks.ListAsync(new TaskQuery(filter) { Limit = limit, IncludeNotes = true }, cancellationToken).ConfigureAwait(false);
                    if (!listed.IsSuccess) return (string.Empty, "错误：" + listed.Error!.Message);
                    var items = listed.Value.Select(task => new JsonObject
                    {
                        ["id"] = task.Id.ToString(),
                        ["title"] = task.Title,
                        ["notes"] = Shorten(task.Notes),
                        ["completed"] = task.IsCompleted
                    }).ToArray();
                    return ("已读取 " + listed.Value.Count + " 条任务", new JsonArray(items).ToJsonString(RequestOptions));
                }
                case "create_task":
                {
                    var title = Text("title").Trim();
                    if (title.Length == 0) return (string.Empty, "错误：缺少 title。");
                    var created = await tasks.CreateAsync(new CreateTaskRequest(title, Text("notes")), cancellationToken).ConfigureAwait(false);
                    if (!created.IsSuccess) return (string.Empty, "错误：" + created.Error!.Message);
                    return ("已创建任务：" + created.Value.Title, TaskJson(created.Value));
                }
                case "update_task":
                {
                    if (!Guid.TryParse(Text("id"), out var id)) return (string.Empty, "错误：id 无效。");
                    var current = await tasks.GetAsync(id, cancellationToken).ConfigureAwait(false);
                    if (!current.IsSuccess) return (string.Empty, "错误：" + current.Error!.Message);
                    var title = Text("title").Trim();
                    var notes = args.TryGetProperty("notes", out _) ? Text("notes") : current.Value.Notes;
                    var completed = Flag("completed");
                    var updated = current.Value;
                    if ((title.Length > 0 && title != current.Value.Title) || notes != current.Value.Notes)
                    {
                        var result = await tasks.UpdateAsync(new UpdateTaskRequest(id, title.Length > 0 ? title : current.Value.Title, notes, current.Value.Revision), cancellationToken).ConfigureAwait(false);
                        if (!result.IsSuccess) return (string.Empty, "错误：" + result.Error!.Message);
                        updated = result.Value;
                    }
                    if (completed is { } flag && flag != updated.IsCompleted)
                    {
                        var result = await tasks.SetCompletedAsync(new SetTaskCompletedRequest(id, flag, updated.Revision), cancellationToken).ConfigureAwait(false);
                        if (!result.IsSuccess) return (string.Empty, "错误：" + result.Error!.Message);
                        updated = result.Value;
                    }
                    var summary = completed == true && !current.Value.IsCompleted ? "已完成任务：" : "已更新任务：";
                    return (summary + updated.Title, TaskJson(updated));
                }
                case "delete_task":
                {
                    if (!Guid.TryParse(Text("id"), out var id)) return (string.Empty, "错误：id 无效。");
                    var current = await tasks.GetAsync(id, cancellationToken).ConfigureAwait(false);
                    if (!current.IsSuccess) return (string.Empty, "错误：" + current.Error!.Message);
                    var removed = await tasks.DeleteAsync(new DeleteTaskRequest(id, current.Value.Revision), cancellationToken).ConfigureAwait(false);
                    if (!removed.IsSuccess) return (string.Empty, "错误：" + removed.Error!.Message);
                    return ("已删除任务：" + current.Value.Title, "{\"deleted\":true}");
                }
                default:
                    return (string.Empty, "错误：未知工具 " + name);
            }
        }
        catch (JsonException)
        {
            return (string.Empty, "错误：工具参数不是有效的 JSON。");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            dependencies.Diagnostics.Report(Guid.NewGuid().ToString("N"), exception);
            return (string.Empty, "错误：工具执行失败。");
        }
    }

    private static string TaskJson(TaskItemDto task) => new JsonObject
    {
        ["id"] = task.Id.ToString(),
        ["title"] = task.Title,
        ["notes"] = Shorten(task.Notes),
        ["completed"] = task.IsCompleted,
        ["revision"] = task.Revision
    }.ToJsonString(RequestOptions);

    private sealed class ToolCallBuilder
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }
}
