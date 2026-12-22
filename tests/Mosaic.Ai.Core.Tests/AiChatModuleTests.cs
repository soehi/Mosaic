using System.Net;
using System.Net.Http;
using System.Text.Json;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Ai.Core.Tests;

public sealed class AiChatModuleTests
{
    private const string ReplyJson = """{"model":"gpt-test-2026","choices":[{"message":{"role":"assistant","content":"你好，我是 AI"}}]}""";

    private static FakeSettingsApi Settings(string baseUrl = "https://api.example.com/v1", string apiKey = "sk-test",
        string model = "gpt-test", string systemPrompt = "系统提示") =>
        new(new Dictionary<string, object?>
        {
            [AiSettingIds.BaseUrl] = baseUrl,
            [AiSettingIds.ApiKey] = apiKey,
            [AiSettingIds.Model] = model,
            [AiSettingIds.SystemPrompt] = systemPrompt
        });

    private static AiChatModule Module(StubHandler handler, FakeSettingsApi settings, RecordingDiagnostics? diagnostics = null, TimeSpan? timeout = null) =>
        new(new(settings, diagnostics ?? new RecordingDiagnostics(), handler, timeout));

    [Fact]
    public async Task Send_posts_openai_compatible_request_with_system_prompt()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings());

        var result = await module.SendAsync([new(AiChatRole.User, "你好")]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("你好，我是 AI", result.Value.Content);
        Assert.Equal("gpt-test-2026", result.Value.Model);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("https://api.example.com/v1/chat/completions", handler.Request.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", handler.Request.Headers.Authorization.Parameter);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("gpt-test", body.RootElement.GetProperty("model").GetString());
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("系统提示", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("你好", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Trailing_slash_and_empty_key_are_supported()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings(baseUrl: "https://api.example.com/v1/", apiKey: ""));

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("https://api.example.com/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Null(handler.Request.Headers.Authorization);
    }

    [Fact]
    public async Task Full_chat_completions_url_is_used_as_is()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings(baseUrl: "https://proxy.example.com/openai/chat/completions"));

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("https://proxy.example.com/openai/chat/completions", handler.Request!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Existing_system_message_is_not_duplicated()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings());
        var history = new List<AiChatMessage> { new(AiChatRole.System, "自定义"), new(AiChatRole.User, "hi") };

        var result = await module.SendAsync(history);

        Assert.True(result.IsSuccess, result.Error?.Message);
        using var body = JsonDocument.Parse(handler.Body!);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("自定义", messages[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Content_parts_array_is_joined()
    {
        var handler = StubHandler.Json("""{"choices":[{"message":{"content":[{"type":"text","text":"第一段"},{"type":"text","text":"第二段"}]}}]}""");
        var module = Module(handler, Settings());

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("第一段\n第二段", result.Value.Content);
        Assert.Equal("gpt-test", result.Value.Model);
    }

    [Fact]
    public async Task Unconfigured_api_returns_validation_failure()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings(baseUrl: ""));

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCodes.ValidationFailed, result.Error!.Code);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Unauthorized_response_hints_at_the_api_key()
    {
        var handler = StubHandler.Json("""{"error":{"message":"Incorrect API key provided"}}""", HttpStatusCode.Unauthorized);
        var module = Module(handler, Settings());

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Equal(TransportErrorCodes.ServerUnavailable, result.Error!.Code);
        Assert.Contains("API Key", result.Error.Message);
        Assert.Contains("Incorrect API key provided", result.Error.Message);
    }

    [Fact]
    public async Task Server_error_includes_error_detail()
    {
        var handler = StubHandler.Json("""{"error":{"message":"model overloaded"}}""", HttpStatusCode.ServiceUnavailable);
        var module = Module(handler, Settings());

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Contains("HTTP 503", result.Error!.Message);
        Assert.Contains("model overloaded", result.Error.Message);
    }

    [Fact]
    public async Task Malformed_response_is_reported_as_unreadable()
    {
        var handler = StubHandler.Json("""{"choices":[]}""");
        var module = Module(handler, Settings());

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Contains("无法解析", result.Error!.Message);
    }

    [Fact]
    public async Task Network_failure_is_reported_and_diagnosed()
    {
        var diagnostics = new RecordingDiagnostics();
        var handler = new StubHandler((_, _, _) => throw new HttpRequestException("No such host is known"));
        var module = Module(handler, Settings(), diagnostics);

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Equal(TransportErrorCodes.NetworkUnavailable, result.Error!.Code);
        Assert.Contains("No such host is known", result.Error.Message);
        Assert.Single(diagnostics.Reports);
    }

    [Fact]
    public async Task Timeout_is_reported_as_request_timeout()
    {
        var handler = new StubHandler(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var module = Module(handler, Settings(), timeout: TimeSpan.FromMilliseconds(80));

        var result = await module.SendAsync([new(AiChatRole.User, "hi")]);

        Assert.False(result.IsSuccess);
        Assert.Equal(TransportErrorCodes.RequestTimeout, result.Error!.Code);
    }

    [Fact]
    public async Task Test_connection_sends_a_ping_message()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, Settings());

        var result = await module.TestAsync("https://api.example.com/v1", "sk-test", "gpt-test");

        Assert.True(result.IsSuccess, result.Error?.Message);
        using var body = JsonDocument.Parse(handler.Body!);
        var messages = body.RootElement.GetProperty("messages");
        var last = messages[messages.GetArrayLength() - 1];
        Assert.Equal("user", last.GetProperty("role").GetString());
        Assert.Equal(AiDefaults.TestPrompt, last.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Empty_reply_is_reported()
    {
        var handler = StubHandler.Json("""{"choices":[{"message":{"content":"   "}}]}""");
        var module = Module(handler, Settings());

        var result = await module.TestAsync("https://api.example.com/v1", "sk-test", "gpt-test");

        Assert.False(result.IsSuccess);
        Assert.Contains("空回复", result.Error!.Message);
    }

    [Fact]
    public async Task Get_configuration_keeps_connection_empty_when_values_are_missing()
    {
        var handler = StubHandler.Json(ReplyJson);
        var module = Module(handler, new FakeSettingsApi(new Dictionary<string, object?>()));

        var result = await module.GetConfigurationAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(string.Empty, result.Value.BaseUrl);
        Assert.Equal(string.Empty, result.Value.Model);
        Assert.Equal(AiDefaults.SystemPrompt, result.Value.SystemPrompt);
        Assert.Equal(string.Empty, result.Value.ApiKey);
        Assert.False(result.Value.IsConfigured);
    }
    [Fact]
    public async Task SendStreaming_emits_sse_deltas_and_returns_full_reply()
    {
        const string sse = """
            data: {"model":"gpt-stream","choices":[{"delta":{"content":"你好"}}]}

            data: {"choices":[{"delta":{"content":"，世界"}}]}

            data: [DONE]

            """;
        var handler = new StubHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream")
        }));
        var module = Module(handler, Settings());
        var deltas = new List<string>();

        var result = await module.SendStreamingAsync([new(AiChatRole.User, "你好")], deltas.Add);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(new[] { "你好", "，世界" }, deltas);
        Assert.Equal("你好，世界", result.Value.Content);
        Assert.Equal("gpt-stream", result.Value.Model);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task ListModels_requests_models_endpoint_with_bearer_and_returns_sorted_unique_ids()
    {
        var handler = StubHandler.Json("""{"object":"list","data":[{"id":"gpt-b","object":"model"},{"id":"gpt-a","object":"model"},{"id":"gpt-b","object":"model"},{"id":"embedding-3","object":"model"}]}""");
        var module = Module(handler, Settings());

        var result = await module.ListModelsAsync("https://api.example.com/v1", "sk-test");

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(["embedding-3", "gpt-a", "gpt-b"], result.Value);
        Assert.Equal(HttpMethod.Get, handler.Request!.Method);
        Assert.Equal("https://api.example.com/v1/models", handler.Request.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", handler.Request.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task ListModels_falls_back_to_saved_configuration_and_strips_chat_completions_suffix()
    {
        var handler = StubHandler.Json("""{"data":[{"id":"local-model"}]}""");
        var module = Module(handler, Settings(baseUrl: "http://localhost:1234/v1/chat/completions"));

        var result = await module.ListModelsAsync();

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(["local-model"], result.Value);
        Assert.Equal("http://localhost:1234/v1/models", handler.Request!.RequestUri!.ToString());
        Assert.Equal("sk-test", handler.Request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task ListModels_reports_unauthorized_and_empty_lists()
    {
        var unauthorized = Module(StubHandler.Json("""{"error":{"message":"Incorrect API key"}}""", HttpStatusCode.Unauthorized), Settings());
        var denied = await unauthorized.ListModelsAsync("https://api.example.com/v1", "bad");
        Assert.False(denied.IsSuccess);
        Assert.Contains("Incorrect API key", denied.Error!.Message);

        var empty = Module(StubHandler.Json("""{"data":[]}"""), Settings());
        var none = await empty.ListModelsAsync("https://api.example.com/v1", "sk-test");
        Assert.False(none.IsSuccess);
        Assert.Contains("没有返回任何可用模型", none.Error!.Message);

        var missingAddress = Module(StubHandler.Json("""{"data":[]}"""), Settings(baseUrl: ""));
        var noAddress = await missingAddress.ListModelsAsync();
        Assert.False(noAddress.IsSuccess);
        Assert.Contains("请先填写 AI API 地址", noAddress.Error!.Message);
    }

    [Fact]
    public void BuildContent_keeps_text_only_messages_and_inlines_text_files()
    {
        Assert.Equal("hello", Mosaic.Ai.Core.AiChatModule.BuildContent(new(AiChatRole.User, "hello"), imageInput: true).GetValue<string>());

        var file = new AiChatAttachment("notes.md", AiChatAttachmentKind.File, "text/markdown", System.Text.Encoding.UTF8.GetBytes("# 标题"));
        var content = Mosaic.Ai.Core.AiChatModule.BuildContent(new(AiChatRole.User, "总结", [file]), imageInput: false);
        var text = System.Text.Json.JsonSerializer.SerializeToNode(content)!;
        var part = text[0]!;
        Assert.Equal("text", part["type"]!.GetValue<string>());
        Assert.Contains("notes.md", part["text"]!.GetValue<string>());
        Assert.Contains("# 标题", part["text"]!.GetValue<string>());
    }

    [Fact]
    public void BuildContent_sends_images_only_when_image_input_is_enabled()
    {
        var image = new AiChatAttachment("shot.png", AiChatAttachmentKind.Image, "image/png", [1, 2, 3]);
        var message = new AiChatMessage(AiChatRole.User, "看图", [image]);

        var enabled = System.Text.Json.JsonSerializer.SerializeToNode(Mosaic.Ai.Core.AiChatModule.BuildContent(message, imageInput: true))!;
        Assert.Equal("image_url", enabled[1]!["type"]!.GetValue<string>());
        Assert.StartsWith("data:image/png;base64,", enabled[1]!["image_url"]!["url"]!.GetValue<string>());

        var disabled = System.Text.Json.JsonSerializer.SerializeToNode(Mosaic.Ai.Core.AiChatModule.BuildContent(message, imageInput: false))!;
        Assert.Equal(2, disabled.AsArray().Count);
        Assert.DoesNotContain(disabled.AsArray(), part => part!["type"]!.GetValue<string>() == "image_url");
    }

    [Fact]
    public void TryBuildModelsEndpoint_handles_base_full_and_models_addresses()
    {
        Assert.True(AiChatModule.TryBuildModelsEndpoint("https://api.example.com/v1", out var basic));
        Assert.Equal("https://api.example.com/v1/models", basic.ToString());

        Assert.True(AiChatModule.TryBuildModelsEndpoint("https://api.example.com/v1/chat/completions", out var full));
        Assert.Equal("https://api.example.com/v1/models", full.ToString());

        Assert.True(AiChatModule.TryBuildModelsEndpoint("https://api.example.com/v1/models", out var models));
        Assert.Equal("https://api.example.com/v1/models", models.ToString());

        Assert.False(AiChatModule.TryBuildModelsEndpoint("api.example.com", out _));
        Assert.False(AiChatModule.TryBuildModelsEndpoint("ftp://api.example.com/v1", out _));
    }
}
