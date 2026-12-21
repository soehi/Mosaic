using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Desktop.Mcp;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop.SmokeTests;

public sealed class TaskMcpTests
{
    [Fact]
    public async Task Mcp_initialize_and_tools_list_expose_document_import_tools()
    {
        var handler = new TaskMcpHandler(new Api(), "0.19.40");
        var initialize = await handler.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""", CancellationToken.None);

        using var init = JsonDocument.Parse(initialize!);
        Assert.Equal("2.0", init.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, init.RootElement.GetProperty("id").GetInt32());
        var result = init.RootElement.GetProperty("result");
        Assert.Equal("2025-06-18", result.GetProperty("protocolVersion").GetString());
        Assert.Equal("mosaic-tasks", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("0.19.40", result.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.True(result.GetProperty("capabilities").TryGetProperty("tools", out _));

        var list = await handler.HandleAsync("""{"jsonrpc":"2.0","id":"t","method":"tools/list"}""", CancellationToken.None);
        using var tools = JsonDocument.Parse(list!);
        var names = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Contains("list_tasks", names);
        Assert.Contains("read_document", names);
        Assert.Contains("import_document", names);
        Assert.Contains("import_tasks", names);
    }

    [Fact]
    public async Task Mcp_import_document_splits_and_merges_markdown()
    {
        var api = new Api();
        var handler = new TaskMcpHandler(api, "0.19.40");
        var path = await WriteTempAsync("# 项目计划\n\n## 任务一\n内容一\n\n## 任务二\n内容二\n");
        try
        {
            var split = await CallAsync(handler, "import_document", new { path, mode = "split" });
            using var splitJson = JsonDocument.Parse(split);
            Assert.Equal(2, splitJson.RootElement.GetProperty("imported").GetInt32());
            Assert.Equal(["任务一", "任务二"], api.Created.Select(request => request.Title).ToArray());
            Assert.Equal("内容一", api.Created[0].Notes);

            api.Created.Clear();
            var merge = await CallAsync(handler, "import_document", new { path, mode = "merge" });
            using var mergeJson = JsonDocument.Parse(merge);
            Assert.Equal(1, mergeJson.RootElement.GetProperty("imported").GetInt32());
            var created = Assert.Single(api.Created);
            Assert.Equal("项目计划", created.Title);
            Assert.Contains("内容二", created.Notes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Mcp_import_tasks_merges_or_splits_ai_analysis()
    {
        var api = new Api();
        var handler = new TaskMcpHandler(api, "0.19.40");

        var split = await CallAsync(handler, "import_tasks", new
        {
            tasks = new[] { new { title = "整理需求", notes = "列出三条" }, new { title = "跟进客户", notes = "" } }
        });
        using (var json = JsonDocument.Parse(split)) Assert.Equal(2, json.RootElement.GetProperty("imported").GetInt32());
        Assert.Equal(["整理需求", "跟进客户"], api.Created.Select(request => request.Title).ToArray());

        api.Created.Clear();
        var merge = await CallAsync(handler, "import_tasks", new
        {
            tasks = new[] { new { title = "整理需求", notes = "列出三条" }, new { title = "跟进客户", notes = "周三前" } },
            mode = "merge",
            title = "本周工作"
        });
        using (var json = JsonDocument.Parse(merge)) Assert.Equal(1, json.RootElement.GetProperty("imported").GetInt32());
        var merged = Assert.Single(api.Created);
        Assert.Equal("本周工作", merged.Title);
        Assert.Contains("## 整理需求", merged.Notes);
        Assert.Contains("周三前", merged.Notes);

        api.Created.Clear();
        var defaultTitle = await CallAsync(handler, "import_tasks", new
        {
            tasks = new[] { new { title = "第一项", notes = "甲" }, new { title = "第二项", notes = "乙" } },
            mode = "merge"
        });
        using (var json = JsonDocument.Parse(defaultTitle)) Assert.Equal(1, json.RootElement.GetProperty("imported").GetInt32());
        Assert.Equal("第一项", Assert.Single(api.Created).Title);
    }

    [Fact]
    public async Task Mcp_read_document_returns_title_text_and_sections()
    {
        var handler = new TaskMcpHandler(new Api(), "0.19.40");
        var path = await WriteTempAsync("# 发布清单\n\n## 回归\n全部通过\n");
        try
        {
            var text = await CallAsync(handler, "read_document", new { path });
            using var json = JsonDocument.Parse(text);
            Assert.Equal("发布清单", json.RootElement.GetProperty("documentTitle").GetString());
            Assert.Contains("全部通过", json.RootElement.GetProperty("text").GetString());
            var sections = json.RootElement.GetProperty("sections").EnumerateArray().ToArray();
            Assert.Equal("回归", Assert.Single(sections).GetProperty("title").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Mcp_list_tasks_returns_existing_tasks()
    {
        var api = new Api();
        api.Tasks.Add(new TaskItemDto(Guid.NewGuid(), "已有任务", "备注", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1));
        var handler = new TaskMcpHandler(api, "0.19.40");

        var text = await CallAsync(handler, "list_tasks", new { filter = "open", limit = 10 });
        using var json = JsonDocument.Parse(text);
        var task = Assert.Single(json.RootElement.GetProperty("tasks").EnumerateArray());
        Assert.Equal("已有任务", task.GetProperty("title").GetString());
        Assert.False(task.GetProperty("completed").GetBoolean());
    }

    [Fact]
    public async Task Mcp_notifications_return_no_response_and_errors_are_reported()
    {
        var handler = new TaskMcpHandler(new Api(), "0.19.40");

        Assert.Null(await handler.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", CancellationToken.None));
        Assert.Null(await handler.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""", CancellationToken.None));

        var unknown = await handler.HandleAsync("""{"jsonrpc":"2.0","id":7,"method":"resources/list"}""", CancellationToken.None);
        using (var json = JsonDocument.Parse(unknown!))
            Assert.Equal(-32601, json.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var malformed = await handler.HandleAsync("{not json", CancellationToken.None);
        using (var json = JsonDocument.Parse(malformed!))
            Assert.Equal(-32700, json.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var missingTool = await handler.HandleAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"missing_tool","arguments":{}}}""", CancellationToken.None);
        using var error = JsonDocument.Parse(missingTool!);
        var result = error.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("未知工具", result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Mcp_server_answers_jsonrpc_over_loopback_http()
    {
        var api = new Api();
        await using var server = new TaskMcpServer(api, new Diagnostics(), 0, "0.19.40");
        Assert.True(server.Start());
        Assert.True(server.IsRunning);
        Assert.StartsWith("http://127.0.0.1:", server.Endpoint);

        var path = await WriteTempAsync("# 导入\n\n## 任务甲\n说明\n");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var body = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "import_document", arguments = new { path, mode = "split" } }
            });
            using var response = await http.PostAsync(server.Endpoint, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(text);
            Assert.Equal("任务甲", Assert.Single(api.Created).Title);
            var payload = json.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
            using var payloadJson = JsonDocument.Parse(payload!);
            Assert.Equal(1, payloadJson.RootElement.GetProperty("imported").GetInt32());

            using var notification = await http.PostAsync(server.Endpoint,
                new StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Accepted, notification.StatusCode);

            using var wrongMethod = await http.GetAsync(server.Endpoint);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);

            using var wrongPath = await http.PostAsync(server.Endpoint.Replace("/mcp", "/other"), new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        }
        finally { File.Delete(path); }
    }

    private static async Task<string> CallAsync(TaskMcpHandler handler, string name, object arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments }
        });
        var response = await handler.HandleAsync(request, CancellationToken.None);
        using var document = JsonDocument.Parse(response!);
        return document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static async Task<string> WriteTempAsync(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-mcp-" + Guid.NewGuid().ToString("N") + ".md");
        await File.WriteAllTextAsync(path, content);
        return path;
    }

    private sealed class Diagnostics : IDiagnosticSink
    {
        internal List<Exception> Errors { get; } = [];
        public void Report(string correlationId, Exception exception) => Errors.Add(exception);
    }

    private sealed class Api : ITasksApi
    {
        internal List<TaskItemDto> Tasks { get; } = [];
        internal List<CreateTaskRequest> Created { get; } = [];

        public Task<OperationResult<TaskItemDto>> CreateAsync(CreateTaskRequest request, CancellationToken cancellationToken = default)
        {
            Created.Add(request);
            var now = DateTimeOffset.UtcNow;
            var created = new TaskItemDto(Guid.NewGuid(), request.Title.Trim(), request.Notes, request.IsCompleted, now, now, 1);
            Tasks.Insert(0, created);
            return Task.FromResult(OperationResult<TaskItemDto>.Success(created));
        }

        public Task<OperationResult<TaskItemDto>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskItemDto>.Success(Tasks.Single(task => task.Id == id)));

        public Task<OperationResult<IReadOnlyList<TaskItemDto>>> ListAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<IReadOnlyList<TaskItemDto>>.Success(Tasks.ToArray()));

        public Task<OperationResult<TaskCountsDto>> CountAsync(TaskQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskCountsDto>.Success(new TaskCountsDto(Tasks.Count, Tasks.Count(task => !task.IsCompleted))));

        public Task<OperationResult<TaskItemDto>> UpdateAsync(UpdateTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> SetCompletedAsync(SetTaskCompletedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<TaskItemDto>> SetArchivedAsync(SetTaskArchivedRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult> DeleteAsync(DeleteTaskRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<OperationResult<TaskConstraintsDto>> GetConstraintsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult<TaskConstraintsDto>.Success(new TaskConstraintsDto(200, 10000, true, false, 1, 10, 20)));
    }
}
