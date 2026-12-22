using Mosaic.Ai.Contracts;
using Mosaic.Settings.Contracts;

namespace Mosaic.Desktop;

internal static class HostSettingsCatalog
{
    internal const string ModuleId = "host";
    internal const string DefaultStorageFilename = "mosaic.sqlite";
    internal const string DefaultStorageLocation = "local-app-data";

    internal static IReadOnlyList<SettingDefinition> Create()
    {
        var definitions = new[]
        {
            Integer("shell.window.minWidth", "Settings.Setting.WindowMinWidth", 960, 900, 2400,
                "Settings.Setting.WindowMinWidth.Description"),
            Integer("shell.window.minHeight", "Settings.Setting.WindowMinHeight", 640, 600, 1200,
                "Settings.Setting.WindowMinHeight.Description"),
            Integer("startup.width", "Settings.Setting.StartupWidth", 1280, 900, 3840,
                "Settings.Setting.StartupWidth.Description"),
            Integer("startup.height", "Settings.Setting.StartupHeight", 860, 600, 2160,
                "Settings.Setting.StartupHeight.Description"),
            Text("storage.filename", "Settings.Setting.DatabaseFilename", DefaultStorageFilename,
                "数据库文件名", "SQLite 数据库文件名", "Settings.Setting.DatabaseFilename.Description"),
            // storage.location stays a host override written by the maintenance page after a verified
            // migration; editing it as plain text created an empty database at the new path.
            new SettingDefinition("host.modules", ModuleId, "启用模块", "重启时启用的模块列表",
                SettingValueKind.ModuleList, BuiltInModuleCatalog.DefaultModules.ToArray(), null, null, null,
                SettingsGroup.StorageSystem, SettingCategory.Advanced, SettingApplyMode.Restart,
                SettingPersistence.HostConfig, "禁用模块可能使依赖或绑定无效",
                DisplayNameKey: "Settings.Setting.EnabledModules",
                DescriptionKey: "Settings.Setting.EnabledModules.Description"),
            new SettingDefinition("host.providers", ModuleId, "能力绑定", "能力提供者映射",
                SettingValueKind.ProviderMap,
                new Dictionary<string, string>(BuiltInModuleCatalog.DefaultProviders, StringComparer.Ordinal),
                null, null, null, SettingsGroup.StorageSystem, SettingCategory.Advanced,
                SettingApplyMode.Restart, SettingPersistence.HostConfig,
                DisplayNameKey: "Settings.Setting.ProviderBindings",
                DescriptionKey: "Settings.Setting.ProviderBindings.Description"),
            Enum("logging.level", "Settings.Setting.LogLevel", "Information",
                ["Debug", "Information", "Warning", "Error", "None"]),
            new SettingDefinition("startup.runAtLogon", ModuleId, "登录后启动 Mosaic", "Windows 登录时使用当前工作区自动启动 Mosaic",
                SettingValueKind.Boolean, false, null, null, null,
                SettingsGroup.StorageSystem, SettingCategory.Normal, SettingApplyMode.Immediate,
                SettingPersistence.HostConfig,
                DisplayNameKey: "Settings.Setting.RunAtLogon", DescriptionKey: "Settings.Setting.RunAtLogon.Description"),
            Integer("logging.retentionDays", "Settings.Setting.LogRetention", 0, 0, 365,
                "Settings.Setting.LogRetention.Description"),
            Integer("diagnostics.singleInstanceRetryMilliseconds", "Settings.Setting.SingleInstanceRetry", 250, 50, 2000,
                "Settings.Setting.SingleInstanceRetry.Description"),
            AiText("ai.api.baseUrl", "Settings.Setting.AiApiBaseUrl", string.Empty, "AI API 地址",
                "OpenAI 兼容接口的基础地址，例如 https://api.openai.com/v1", "Settings.Setting.AiApiBaseUrl.Description"),
            AiText("ai.api.key", "Settings.Setting.AiApiKey", string.Empty, "AI API Key",
                "访问 AI API 的密钥；本地模型服务可留空", "Settings.Setting.AiApiKey.Description"),
            AiText("ai.api.model", "Settings.Setting.AiApiModel", string.Empty, "AI 模型",
                "对话使用的模型名称，例如 gpt-4o-mini", "Settings.Setting.AiApiModel.Description"),
            new SettingDefinition("ai.api.imageInput", ModuleId, "AI 支持图片输入", "开启后，拖入聊天窗口的图片会随消息一起发送给 AI",
                SettingValueKind.Boolean, false, null, null, null,
                SettingsGroup.Ai, SettingCategory.Normal, SettingApplyMode.Immediate,
                SettingPersistence.HostConfig,
                DisplayNameKey: "Settings.Setting.AiImageInput", DescriptionKey: "Settings.Setting.AiImageInput.Description"),
            Integer("ai.chat.contextMessages", "Settings.Setting.AiContextMessages", AiDefaults.ContextMessages, 1, 100,
                "Settings.Setting.AiContextMessages.Description"),
            AiText("ai.chat.systemPrompt", "Settings.Setting.AiSystemPrompt", AiDefaults.SystemPrompt, "AI 系统提示词",
                "每次对话前发送给 AI 的系统提示词", "Settings.Setting.AiSystemPrompt.Description"),
            new SettingDefinition("mcp.server.enabled", ModuleId, "启用本地 MCP 服务", "允许 AI 客户端通过本机 MCP 端点读取文件并导入任务",
                SettingValueKind.Boolean, true, null, null, null,
                SettingsGroup.Ai, SettingCategory.Normal, SettingApplyMode.Restart,
                SettingPersistence.HostConfig,
                DisplayNameKey: "Settings.Setting.McpServerEnabled", DescriptionKey: "Settings.Setting.McpServerEnabled.Description"),
            Integer("mcp.server.port", "Settings.Setting.McpServerPort", AiDefaults.McpPort, 1024, 65535,
                "Settings.Setting.McpServerPort.Description", SettingsGroup.Ai)
        };
        return definitions;
    }

    private static SettingDefinition Integer(
        string id,
        string displayNameKey,
        int defaultValue,
        int minimum,
        int maximum,
        string descriptionKey,
        SettingsGroup group = SettingsGroup.StorageSystem,
        SettingCategory category = SettingCategory.Advanced) =>
        new(id, ModuleId, id, id, SettingValueKind.Integer, defaultValue, minimum, maximum, null,
            group, category, SettingApplyMode.Restart,
            SettingPersistence.HostConfig, DisplayNameKey: displayNameKey, DescriptionKey: descriptionKey);

    // AI 设置即时生效（每次请求都读取当前值），默认放在「AI 与 MCP」设置页里编辑。
    private static SettingDefinition AiText(
        string id,
        string displayNameKey,
        string defaultValue,
        string displayName,
        string description,
        string descriptionKey) =>
        new(id, ModuleId, displayName, description, SettingValueKind.String, defaultValue, null, null, null,
            SettingsGroup.Ai, SettingCategory.Normal, SettingApplyMode.Immediate,
            SettingPersistence.HostConfig, DisplayNameKey: displayNameKey, DescriptionKey: descriptionKey);

    private static SettingDefinition Text(
        string id,
        string displayNameKey,
        string defaultValue,
        string displayName,
        string description,
        string descriptionKey) =>
        new(id, ModuleId, displayName, description, SettingValueKind.String, defaultValue, null, null, null,
            SettingsGroup.StorageSystem, SettingCategory.Advanced, SettingApplyMode.Restart,
            SettingPersistence.HostConfig, DisplayNameKey: displayNameKey, DescriptionKey: descriptionKey);

    private static SettingDefinition Enum(
        string id,
        string displayNameKey,
        string defaultValue,
        IReadOnlyList<string> allowedValues) =>
        new(id, ModuleId, id, id, SettingValueKind.Enum, defaultValue, null, null, allowedValues,
            SettingsGroup.StorageSystem, SettingCategory.Advanced, SettingApplyMode.Restart,
            SettingPersistence.HostConfig,
            DisplayNameKey: displayNameKey,
            DescriptionKey: displayNameKey + ".Description",
            Options: allowedValues.Select(value => new SettingOption(value, "Setting.Value." + value)).ToArray());
}
