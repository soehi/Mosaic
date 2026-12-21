using Mosaic.Ai.Contracts;
using Mosaic.Ai.Wpf.Internal;
using Mosaic.Contracts;
using Mosaic.Presentation.Contracts;
using Mosaic.Presentation.Wpf;
using Mosaic.Settings.Contracts;

namespace Mosaic.Ai.Wpf;

public sealed record AiUiDependencies(
    IAiChatApi Chat,
    ISettingsApi Settings,
    IMcpServerInfo? Mcp,
    IDiagnosticSink Diagnostics,
    SettingsPageRegistry? SettingsPages = null);

/// <summary>
/// AI 界面模块：提供「AI 聊天」导航页与设置里的「AI 与 MCP」页（AI API 入口、MCP 端点与客户端配置）。
/// </summary>
public sealed class AiUiModule(AiUiDependencies dependencies) : IModuleActivation, IUiModule, ISettingsPageModule
{
    private IDisposable? _localizationRegistration;
    private IDisposable? _pageRegistration;

    public static ModuleManifest Definition { get; } = new(
        "ai-ui",
        [new("ai.ui", 1)],
        [new("ai.chat", 1), new("settings.api", 1)],
        "Owns the AI chat page and the AI & MCP settings page.");

    public ModuleManifest Manifest => Definition;

    public IReadOnlyList<NavigationItem> Navigation { get; } =
    [
        new("ai.chat.navigation", "AI 聊天", "ai", "ai.chat", 120, "Ai.Navigation.Chat")
    ];

    public IReadOnlyList<ViewContribution> Views { get; } =
    [
        new("ai.chat", new AiChatViewFactory(dependencies))
    ];

    public IReadOnlyList<SettingsPageContribution> SettingsPages { get; } =
    [
        new(nameof(SettingsGroup.Ai), "ai.settings", new AiSettingsViewFactory(dependencies))
    ];

    public Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _localizationRegistration ??= MosaicLocalizationManager.Register(
            "ai-ui",
            language => AiLocalizationDictionaries.Dictionary(language == MosaicLanguage.English));
        _pageRegistration ??= dependencies.SettingsPages?.Register(
            new SettingsPageContribution(
                nameof(SettingsGroup.Ai),
                "ai.settings",
                new AiSettingsViewFactory(dependencies)));
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _pageRegistration?.Dispose();
        _pageRegistration = null;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _localizationRegistration?.Dispose();
        _localizationRegistration = null;
        _pageRegistration?.Dispose();
        _pageRegistration = null;
        return ValueTask.CompletedTask;
    }
}
