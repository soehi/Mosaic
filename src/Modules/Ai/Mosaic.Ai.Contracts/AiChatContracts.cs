using Mosaic.Contracts;

namespace Mosaic.Ai.Contracts;

/// <summary>对话角色：与 OpenAI 兼容的 chat/completions 消息角色一一对应。</summary>
public enum AiChatRole { System, User, Assistant }

public sealed record AiChatMessage(AiChatRole Role, string Content);

public sealed record AiChatReply(string Content, string Model);

/// <summary>AI API 的有效配置；地址与模型都非空才视为已配置，密钥允许为空以兼容本地模型服务。</summary>
public sealed record AiChatConfiguration(string BaseUrl, string ApiKey, string Model, string SystemPrompt)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Model);
}

public sealed record McpToolInfo(string Name, string Description);

/// <summary>本地 MCP 端点的实时状态，供设置页展示端点与连接配置。</summary>
public sealed record McpServerInfo(bool Enabled, bool Running, int Port, string? Endpoint, IReadOnlyList<McpToolInfo> Tools);

/// <summary>由宿主实现的 MCP 状态查询；模块通过契约读取，不直接引用宿主。</summary>
public interface IMcpServerInfo
{
    McpServerInfo Current { get; }
}

/// <summary>AI 聊天能力：读取当前 AI API 配置、发送对话与测试连接。</summary>
public interface IAiChatApi
{
    Task<OperationResult<AiChatConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<AiChatReply>> SendAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken cancellationToken = default);
    Task<OperationResult<AiChatReply>> TestAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// 流式发送对话：每收到一段回复文本调用 <paramref name="onDelta"/>，AI 通过工具修改任务时调用
    /// <paramref name="onActivity"/> 报告动作摘要。默认实现退回 <see cref="SendAsync"/> 并一次性回调全文，
    /// 供不关心流式的测试替身复用。
    /// </summary>
    async Task<OperationResult<AiChatReply>> SendStreamingAsync(IReadOnlyList<AiChatMessage> messages, Action<string> onDelta, Action<string>? onActivity = null, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(messages, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess) onDelta(result.Value.Content);
        return result;
    }
}

/// <summary>宿主设置里与 AI 和 MCP 相关的定义 ID，UI 与核心共用同一份字面量。</summary>
public static class AiSettingIds
{
    public const string BaseUrl = "ai.api.baseUrl";
    public const string ApiKey = "ai.api.key";
    public const string Model = "ai.api.model";
    public const string SystemPrompt = "ai.chat.systemPrompt";
    public const string McpEnabled = "mcp.server.enabled";
    public const string McpPort = "mcp.server.port";
}

/// <summary>AI 与 MCP 的默认值：设置页未读到保存值时回退到这里，与宿主设置定义保持一致。</summary>
public static class AiDefaults
{
    public const string BaseUrl = "https://api.openai.com/v1";
    public const string Model = "gpt-4o-mini";
    public const string SystemPrompt = "你是 Mosaic 的 AI 助手，帮助用户整理任务、拆解步骤并给出清晰可执行的建议。回答简洁并使用用户的语言。";
    public const int McpPort = 39217;
    public const string TestPrompt = "请只回复 OK，用于测试连接。";
    public const string ImportSystemPrompt = "你是任务整理助手。阅读文档后列出可执行的任务，每条包含标题与备注。只输出 JSON 数组，格式为 [{\"title\":\"任务标题\",\"notes\":\"任务备注\"}]，不要输出解释或代码块标记；文档没有可执行内容时输出 []。任务使用文档的语言。";
    public const string ImportPrompt = "请从下面的文档中列出任务，只输出 JSON 数组：";

    public static IReadOnlyList<McpToolInfo> McpTools { get; } =
    [
        new("list_tasks", "列出任务（标题、备注、完成状态、计划日期）"),
        new("read_document", "读取并解析 Word/Markdown 文件"),
        new("import_document", "按文件结构导入任务（split 多条 / merge 单条）"),
        new("import_tasks", "导入 AI 分析后的任务（split / merge）")
    ];
}
