using Mosaic.Presentation.Contracts;

namespace Mosaic.Ai.Wpf.Internal;

internal sealed class AiChatViewFactory(AiUiDependencies dependencies) : IViewFactory
{
    private static void DefaultCopy(string text) => System.Windows.Clipboard.SetText(text);

    public ViewPage Create()
    {
        var settings = new AiSettingsViewModel(dependencies.Settings, dependencies.Chat, dependencies.Mcp, dependencies.Diagnostics, DefaultCopy);
        settings.EmbeddedView = new Views.AiSettingsView { DataContext = settings };
        var model = new AiChatViewModel(dependencies.Chat, dependencies.Diagnostics, dependencies.Mcp, DefaultCopy, settings);
        var view = new Views.AiChatView { DataContext = model };
        return new ViewPage(view, model);
    }
}

internal sealed class AiSettingsViewFactory(AiUiDependencies dependencies) : IViewFactory
{
    public ViewPage Create()
    {
        var model = new AiSettingsViewModel(dependencies.Settings, dependencies.Chat, dependencies.Mcp, dependencies.Diagnostics);
        var view = new Views.AiSettingsView { DataContext = model };
        return new ViewPage(view, model);
    }
}
