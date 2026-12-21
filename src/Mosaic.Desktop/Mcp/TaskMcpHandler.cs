using System.Text.Encodings.Web;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop.Mcp;

/// <summary>
/// MCP（Model Context Protocol）JSON-RPC 2.0 处理器：让 AI 客户端通过本地端点读取 Word/Markdown 文件、
/// 分析内容并把任务导入 Mosaic。工具执行走与桌面 UI 相同的 <see cref="ITasksApi"/>（含同步外发与变更通知）。
/// </summary>
internal sealed class TaskMcpHandler(ITasksApi api, string serverVersion)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly object[] Tools =
    [
        new
        {
            name = "list_tasks",
            description = "列出 Mosaic 中的任务（标题、备注、完成状态、计划日期），供 AI 了解已有任务后再决定导入方式。",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["filter"] = new { type = "string", @enum = new[] { "all", "open", "completed" }, description = "筛选：all（默认）/ open 未完成 / completed 已完成" },
                    ["includeArchived"] = new { type = "boolean", description = "是否包含已归档任务，默认 false" },
                    ["limit"] = new { type = "integer", minimum = 1, maximum = 200, description = "最多返回条数，默认 100" }
                }
            }
        },
        new
        {
            name = "read_document",
            description = "读取并解析 Word (.docx) 或 Markdown (.md/.markdown) 文件，返回文档标题、全文与分节标题，供 AI 分析后调用 import_tasks 导入。",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["path"] = new { type = "string", description = "本机文件的绝对路径（.docx / .md / .markdown）" }
                },
                required = new[] { "path" }
            }
        },
        new
        {
            name = "import_document",
            description = "直接按文件结构导入任务：Word (.docx) 或 Markdown (.md/.markdown)。mode=split 一份文件生成多条任务（标题/列表项作为任务名）；mode=merge 整篇文档合并为一条任务（任务名为文档标题，缺失时用文件名）。",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["path"] = new { type = "string", description = "本机文件的绝对路径（.docx / .md / .markdown）" },
                    ["mode"] = new { type = "string", @enum = new[] { "split", "merge" }, description = "split：一个文件多条任务；merge：合并为单个任务（默认 split）" }
                },
                required = new[] { "path" }
            }
        },
        new
        {
            name = "import_tasks",
            description = "把 AI 分析后的任务写入 Mosaic。mode=split 每条生成一个任务；mode=merge 合并为单个任务（标题取 title 或第一条任务标题，备注拼接各条标题与内容）。",
            inputSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["tasks"] = new
                    {
                        type = "array",
                        description = "待导入任务列表",
                        items = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["title"] = new { type = "string", description = "任务名" },
                                ["notes"] = new { type = "string", description = "任务备注/正文" }
                            },
                            required = new[] { "title" }
                        }
                    },
                    ["mode"] = new { type = "string", @enum = new[] { "split", "merge" }, description = "split：多条任务；merge：合并为单个任务（默认 split）" },
                    ["title"] = new { type = "string", description = "仅 mode=merge 时生效：合并后的任务名" }
                },
                required = new[] { "tasks" }
            }
        }
    ];

    /// <summary>处理一条 JSON-RPC 消息；通知（无 id）返回 null，不写响应体。</summary>
    internal async Task<string?> HandleAsync(string body, CancellationToken cancellationToken)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(body); }
        catch (JsonException) { return SerializeError(null, -32700, "Parse error"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return SerializeError(null, -32600, "Invalid Request");
            JsonElement? id = root.TryGetProperty("id", out var idValue) ? idValue.Clone() : null;
            if (!root.TryGetProperty("method", out var methodValue) || methodValue.ValueKind != JsonValueKind.String)
                return id is null ? null : SerializeError(id, -32600, "Invalid Request");
            var method = methodValue.GetString()!;
            var parameters = root.TryGetProperty("params", out var paramsValue) && paramsValue.ValueKind == JsonValueKind.Object ? paramsValue : default;
            object? result;
            switch (method)
            {
                case "initialize":
                    result = new
                    {
                        protocolVersion = StringArg(parameters, "protocolVersion") ?? "2025-06-18",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "mosaic-tasks", version = serverVersion }
                    };
                    break;
                case "notifications/initialized":
                case "notifications/cancelled":
                    return null;
                case "ping":
                    result = new { };
                    break;
                case "tools/list":
                    result = new { tools = Tools };
                    break;
                case "tools/call":
                {
                    var toolName = StringArg(parameters, "name");
                    if (string.IsNullOrWhiteSpace(toolName)) return id is null ? null : SerializeError(id, -32602, "Missing tool name");
                    var arguments = parameters.TryGetProperty("arguments", out var argsValue) && argsValue.ValueKind == JsonValueKind.Object ? argsValue : default;
                    var (text, isError) = await CallToolAsync(toolName, arguments, cancellationToken).ConfigureAwait(false);
                    result = new { content = new[] { new { type = "text", text } }, isError };
                    break;
                }
                default:
                    return id is null ? null : SerializeError(id, -32601, "Method not found: " + method);
            }
            return id is null ? null : SerializeResult(id, result);
        }
    }

    private async Task<(string Text, bool IsError)> CallToolAsync(string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            return name switch
            {
                "list_tasks" => (await ListTasksAsync(arguments, cancellationToken).ConfigureAwait(false), false),
                "read_document" => (ReadDocument(arguments), false),
                "import_document" => (await ImportDocumentAsync(arguments, cancellationToken).ConfigureAwait(false), false),
                "import_tasks" => (await ImportTasksAsync(arguments, cancellationToken).ConfigureAwait(false), false),
                _ => ("未知工具：" + name, true)
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ("工具执行失败：" + ex.Message, true);
        }
    }

    private async Task<string> ListTasksAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var filter = StringArg(arguments, "filter") switch
        {
            "open" => TaskFilter.Open,
            "completed" => TaskFilter.Completed,
            _ => TaskFilter.All
        };
        var query = new TaskQuery(filter, TaskSortOrder.CreatedDesc)
        {
            ArchiveScope = BoolArg(arguments, "includeArchived") == true ? TaskArchiveScope.All : TaskArchiveScope.Active,
            Limit = Math.Clamp(IntArg(arguments, "limit") ?? 100, 1, 200)
        };
        var result = await api.ListAsync(query, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess) return Serialize(new { error = result.Error!.Message });
        return Serialize(new
        {
            tasks = result.Value.Select(task => new
            {
                id = task.Id,
                title = task.Title,
                notes = task.Notes,
                completed = task.IsCompleted,
                archived = task.IsArchived,
                plannedDate = task.PlannedDateUtc?.ToString("yyyy-MM-dd")
            })
        });
    }

    private static string ReadDocument(JsonElement arguments)
    {
        var path = RequirePath(arguments);
        var document = TaskDocumentImport.Read(path, TaskImportMode.Split);
        var text = TaskDocumentImport.ReadPlainText(path);
        return Serialize(new
        {
            fileName = document.FileName,
            documentTitle = document.DocumentTitle,
            text,
            sections = document.Drafts.Select(draft => new { title = draft.Title, notes = draft.Notes })
        });
    }

    private async Task<string> ImportDocumentAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var path = RequirePath(arguments);
        var mode = ParseMode(StringArg(arguments, "mode"));
        var document = TaskDocumentImport.Read(path, mode);
        var drafts = document.Drafts.Select(draft => (draft.Title, draft.Notes)).ToList();
        return await CreateTasksAsync(drafts, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ImportTasksAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("tasks", out var tasksValue) || tasksValue.ValueKind != JsonValueKind.Array)
            return Serialize(new { error = "缺少 tasks 数组。" });
        var drafts = new List<(string Title, string Notes)>();
        foreach (var item in tasksValue.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = (StringArg(item, "title") ?? string.Empty).Trim();
            if (title.Length == 0) continue;
            drafts.Add((title, (StringArg(item, "notes") ?? string.Empty).Trim()));
        }
        if (drafts.Count == 0) return Serialize(new { error = "tasks 中没有带 title 的任务。" });
        if (ParseMode(StringArg(arguments, "mode")) == TaskImportMode.Merge)
        {
            var title = (StringArg(arguments, "title") ?? drafts[0].Title).Trim();
            if (title.Length == 0) title = drafts[0].Title;
            var notes = string.Join("\n\n", drafts.Select(draft => draft.Notes.Length > 0 ? $"## {draft.Title}\n{draft.Notes}" : $"## {draft.Title}"));
            drafts = [(title, notes)];
        }
        return await CreateTasksAsync(drafts, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CreateTasksAsync(IReadOnlyList<(string Title, string Notes)> drafts, CancellationToken cancellationToken)
    {
        var created = new List<object>();
        var errors = new List<string>();
        foreach (var (title, notes) in drafts)
        {
            var trimmed = title.Trim();
            if (trimmed.Length == 0) { errors.Add("空任务名已跳过"); continue; }
            var result = await api.CreateAsync(new CreateTaskRequest(trimmed, notes.Trim()), cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess) created.Add(new { id = result.Value.Id, title = result.Value.Title });
            else errors.Add(trimmed + "：" + result.Error!.Message);
        }
        return Serialize(new { imported = created.Count, skipped = errors.Count, tasks = created, errors });
    }

    private static string RequirePath(JsonElement arguments)
    {
        var path = StringArg(arguments, "path");
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("缺少 path 参数。");
        if (!TaskDocumentImport.IsSupported(path)) throw new InvalidOperationException("仅支持 .docx 与 .md/.markdown 文件。");
        if (!File.Exists(path)) throw new FileNotFoundException("文件不存在：" + path, path);
        return path;
    }

    private static TaskImportMode ParseMode(string? mode) =>
        string.Equals(mode, "merge", StringComparison.OrdinalIgnoreCase) ? TaskImportMode.Merge : TaskImportMode.Split;

    private static string? StringArg(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? BoolArg(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static int? IntArg(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string SerializeResult(JsonElement? id, object? result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOptions);

    private static string SerializeError(JsonElement? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOptions);
}
