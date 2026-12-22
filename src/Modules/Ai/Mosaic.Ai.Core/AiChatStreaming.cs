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
    private const string ToolInstruction = "你可以调用任务工具读取或修改 Mosaic 里的任务，包括已归档的任务：用 list_tasks 的 archive 参数查看 archived 或 all；用 archive_task 归档、restore_task 恢复；update_task 和 delete_task 同样适用于已归档的任务。修改后请告诉用户改了哪些任务。";

    public async Task<OperationResult<AiChatReply>> SendStreamingAsync(IReadOnlyList<AiChatMessage> messages, Action<string> onDelta, Action<string>? onActivity = null, CancellationToken cancellationToken = default)
    {
        var configuration = await GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
        if (!configuration.IsSuccess) return OperationResult<AiChatReply>.Failure(configuration.Error!);
        var config = configuration.Value;
        if (!config.IsConfigured)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "尚未配置 AI API，请先打开右侧的「连接与设置」填写 API 地址与模型。"));
        var outgoing = BuildMessages(config, messages);
        if (outgoing.Count == 0)
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed, "消息不能为空。"));
        if (!TryBuildEndpoint(config.BaseUrl, out var endpoint))
            return OperationResult<AiChatReply>.Failure(new(ErrorCodes.ValidationFailed,
                "AI API 地址无效，需要以 http:// 或 https:// 开头的完整地址。"));
        var options = await GetOptionsAsync(cancellationToken).ConfigureAwait(false);
        var imageInput = options.IsSuccess && options.Value.ImageInput;
        var contextLimit = options.IsSuccess ? options.Value.ContextMessages : AiDefaults.ContextMessages;
        // 只携带最近 N 条历史；当前这条用户消息始终保留。
        var recent = outgoing.Count > contextLimit + 1
            ? outgoing.GetRange(outgoing.Count - contextLimit - 1, contextLimit + 1)
            : outgoing;
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in recent)
        {
            if (message.Role != AiChatRole.User || message.Attachments is null) continue;
            foreach (var attachment in message.Attachments)
                if (attachment.Kind == AiChatAttachmentKind.File) files[attachment.Name] = ReadAttachmentText(attachment);
        }

        var tools = BuildTools(files);
        var conversation = new JsonArray();
        if (tools is not null)
            conversation.Add(new JsonObject { ["role"] = "system", ["content"] = ToolInstruction });
        foreach (var item in recent)
            conversation.Add(new JsonObject { ["role"] = RoleName(item.Role), ["content"] = BuildContent(item, imageInput) });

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
                    var (activity, result) = await ExecuteToolAsync(files, call.Name, call.Arguments.ToString(), timeout.Token).ConfigureAwait(false);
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

    private const int FileTextMaxCharacters = 20000;
    private const string FileSectionPrefix = "### ";
    private const string FileSectionSuffix = ":";
    private const string TruncatedSuffix = " (file truncated)";

    /// <summary>
    /// 组装单条消息的 content：没有附件时是纯文本；有附件时是 OpenAI 兼容的多段数组：
    /// 图片（仅在开启图片输入时）用 image_url，文本文件的内容作为段落附在消息里。
    /// </summary>
    internal static JsonNode BuildContent(AiChatMessage message, bool imageInput)
    {
        if (message.Role != AiChatRole.User || message.Attachments is not { Count: > 0 })
            return message.Content;
        var parts = new JsonArray();
        var files = message.Attachments.Where(item => item.Kind == AiChatAttachmentKind.File).ToArray();
        var images = message.Attachments.Where(item => item.Kind == AiChatAttachmentKind.Image).ToArray();
        var text = message.Content;
        if (files.Length > 0)
        {
            var builder = new StringBuilder(text);
            foreach (var file in files)
                builder.AppendLine().AppendLine().Append(FileSectionPrefix).Append(file.Name).Append(FileSectionSuffix).AppendLine(ReadAttachmentText(file));
            text = builder.ToString();
        }
        if (text.Length > 0) parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var image in images)
        {
            if (imageInput)
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = "data:" + image.MediaType + ";base64," + Convert.ToBase64String(image.Data) }
                });
            else
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = ImageIgnoredNotice });
        }
        return parts.Count == 0 ? message.Content : parts;
    }

    private const string ImageIgnoredNotice = "(image skipped: enable image input in Connection & settings)";

    /// <summary>读取拖入的文本文件并限制长度，避免单条消息占满上下文。</summary>
    internal static string ReadAttachmentText(AiChatAttachment attachment)
    {
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(attachment.Data).Trim();
            return text.Length <= FileTextMaxCharacters ? text : text[..FileTextMaxCharacters] + TruncatedSuffix;
        }
        catch (Exception)
        {
            return "(file content could not be read)";
        }
    }

    private JsonArray? BuildTools(IReadOnlyDictionary<string, string> files)
    {
        if (dependencies.Tasks is null && files.Count == 0) return null;
        var tools = new JsonArray(
            Tool("list_tasks", "列出 Mosaic 中的任务（可查看进行中、已归档或全部）", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["archive"] = new JsonObject { ["type"] = "string", ["description"] = "active（默认，未归档）/ archived（已归档）/ all（全部）", ["enum"] = new JsonArray("active", "archived", "all") },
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
            Tool("archive_task", "归档任务（从常用列表移到已归档，可恢复）", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "任务 Id" }
                },
                ["required"] = new JsonArray("id")
            }),
            Tool("restore_task", "把已归档的任务恢复到常用列表", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["description"] = "任务 Id" }
                },
                ["required"] = new JsonArray("id")
            }),
            Tool("delete_task", "删除任务（包括已归档的任务，不可恢复）", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string", ["description"] = "任务 Id" } },
                ["required"] = new JsonArray("id")
            }));
        if (files.Count > 0)
            tools.Add(Tool("read_file", "读取用户拖入聊天的文本文件的完整内容", new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "文件名" }
                },
                ["required"] = new JsonArray("name")
            }));
        return tools;
    }

    private static JsonObject Tool(string name, string description, JsonObject parameters) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = name, ["description"] = description, ["parameters"] = parameters }
    };

    private async Task<(string Activity, string Result)> ExecuteToolAsync(IReadOnlyDictionary<string, string> files, string name, string arguments, CancellationToken cancellationToken)
    {
        var tasks = dependencies.Tasks;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            var args = document.RootElement;
            string Text(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            bool? Flag(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) ? value.GetBoolean() : null;
            int? Number(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
            if (string.Equals(name, "read_file", StringComparison.Ordinal))
            {
                var fileName = Text("name").Trim();
                var match = files.Keys.FirstOrDefault(key => string.Equals(key, fileName, StringComparison.OrdinalIgnoreCase))
                    ?? files.Keys.FirstOrDefault(key => key.Contains(fileName, StringComparison.OrdinalIgnoreCase));
                return match is null
                    ? (string.Empty, "错误：没有找到名为「" + fileName + "」的文件。")
                    : ("已读取文件：" + match, files[match]);
            }
            if (tasks is null) return (string.Empty, "错误：任务工具不可用。");
            switch (name)
            {
                case "list_tasks":
                {
                    var filter = Text("filter").ToLowerInvariant() switch { "open" => TaskFilter.Open, "completed" => TaskFilter.Completed, _ => TaskFilter.All };
                    var limit = Math.Clamp(Number("limit") ?? 20, 1, 50);
                    var scope = Text("archive").ToLowerInvariant() switch { "archived" => TaskArchiveScope.Archived, "all" => TaskArchiveScope.All, _ => TaskArchiveScope.Active };
                    var listed = await tasks.ListAsync(new TaskQuery(filter) { ArchiveScope = scope, Limit = limit, IncludeNotes = true }, cancellationToken).ConfigureAwait(false);
                    if (!listed.IsSuccess) return (string.Empty, "错误：" + listed.Error!.Message);
                    var items = listed.Value.Select(task => new JsonObject
                    {
                        ["id"] = task.Id.ToString(),
                        ["title"] = task.Title,
                        ["notes"] = Shorten(task.Notes),
                        ["completed"] = task.IsCompleted,
                        ["archived"] = task.ArchivedAtUtc is not null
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
                case "archive_task":
                case "restore_task":
                {
                    if (!Guid.TryParse(Text("id"), out var id)) return (string.Empty, "错误：id 无效。");
                    var archiving = string.Equals(name, "archive_task", StringComparison.Ordinal);
                    var target = await tasks.GetAsync(id, cancellationToken).ConfigureAwait(false);
                    if (!target.IsSuccess) return (string.Empty, "错误：" + target.Error!.Message);
                    if ((target.Value.ArchivedAtUtc is not null) == archiving)
                        return (archiving ? "任务已归档：" : "任务未归档：", TaskJson(target.Value));
                    var changed = await tasks.SetArchivedAsync(new SetTaskArchivedRequest(id, archiving, target.Value.Revision), cancellationToken).ConfigureAwait(false);
                    if (!changed.IsSuccess) return (string.Empty, "错误：" + changed.Error!.Message);
                    return (archiving ? "已归档任务：" : "已恢复任务：", TaskJson(changed.Value));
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
