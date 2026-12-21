using System.Net.Http;
using System.Text.Json;
using Mosaic.Ai.Contracts;
using Mosaic.Contracts;

namespace Mosaic.Ai.Core.Tests;

public sealed class AiImportTests
{
    private static string WriteMarkdown(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "mosaic-ai-import-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Analyze_without_ai_configuration_lists_local_parse_results()
    {
        var path = WriteMarkdown("# 发布计划\n- 准备安装包\n- 同步官网\n");
        try
        {
            var settings = new FakeSettingsApi(new Dictionary<string, object?>
            {
                [AiSettingIds.BaseUrl] = string.Empty, [AiSettingIds.ApiKey] = string.Empty, [AiSettingIds.Model] = string.Empty
            });
            var handler = StubHandler.Json("{}");
            var module = new AiChatModule(new(settings, new RecordingDiagnostics(), handler));

            var result = await module.AnalyzeAsync(path);

            Assert.True(result.IsSuccess);
            Assert.False(result.Value.AnalyzedByAi);
            Assert.Equal(0, handler.Calls);
            Assert.NotEmpty(result.Value.Tasks);
            Assert.Equal(Path.GetFileNameWithoutExtension(path), result.Value.SourceName);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Analyze_sends_document_to_ai_and_parses_fenced_json_list()
    {
        var path = WriteMarkdown("# 发布计划\n- 准备安装包\n- 同步官网\n");
        try
        {
            var settings = new FakeSettingsApi(new Dictionary<string, object?>
            {
                [AiSettingIds.BaseUrl] = "https://api.example.com/v1", [AiSettingIds.ApiKey] = "sk-test",
                [AiSettingIds.Model] = "gpt-test", [AiSettingIds.SystemPrompt] = "聊天提示"
            });
            var content = "```json\n[{\"title\":\"准备安装包\",\"notes\":\"构建 MSI\"},{\"title\":\"同步官网\",\"notes\":\"\"}]\n```";
            var reply = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
            var handler = StubHandler.Json(reply);
            var module = new AiChatModule(new(settings, new RecordingDiagnostics(), handler));

            var result = await module.AnalyzeAsync(path);

            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.True(result.Value.AnalyzedByAi);
            Assert.Equal(1, handler.Calls);
            Assert.Contains("准备安装包", handler.Body);
            Assert.Contains("你是任务整理助手", handler.Body);
            Assert.Contains("只输出 JSON 数组", handler.Body);
            Assert.DoesNotContain("聊天提示", handler.Body);
            Assert.Collection(result.Value.Tasks,
                first => { Assert.Equal("准备安装包", first.Title); Assert.Equal("构建 MSI", first.Notes); },
                second => { Assert.Equal("同步官网", second.Title); Assert.Equal(string.Empty, second.Notes); });
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Analyze_reports_failure_when_ai_reply_is_not_a_task_list()
    {
        var path = WriteMarkdown("- 任务一\n");
        try
        {
            var settings = new FakeSettingsApi(new Dictionary<string, object?>
            {
                [AiSettingIds.BaseUrl] = "https://api.example.com/v1", [AiSettingIds.ApiKey] = "sk-test", [AiSettingIds.Model] = "gpt-test"
            });
            var reply = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "无法处理这份文档" } } } });
            var module = new AiChatModule(new(settings, new RecordingDiagnostics(), StubHandler.Json(reply)));

            var result = await module.AnalyzeAsync(path);

            Assert.False(result.IsSuccess);
            Assert.Contains("无法解析", result.Error!.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Analyze_rejects_missing_or_unsupported_files()
    {
        var module = new AiChatModule(new(new FakeSettingsApi(new Dictionary<string, object?>()), new RecordingDiagnostics(), StubHandler.Json("{}")));
        Assert.False((await module.AnalyzeAsync(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".md"))).IsSuccess);

        var path = Path.Combine(Path.GetTempPath(), "mosaic-ai-import-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, "hello");
        try
        {
            var result = await module.AnalyzeAsync(path);
            Assert.False(result.IsSuccess);
            Assert.Contains("Word", result.Error!.Message);
        }
        finally { File.Delete(path); }
    }
}
