using Mosaic.Presentation.Contracts;

namespace Mosaic.Ai.Wpf.Internal;

internal sealed class AiChatViewFactory(AiUiDependencies dependencies) : IViewFactory
{
    private static System.Windows.Window? Owner() =>
        System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(window => window.IsVisible && window.IsActive)
        ?? (System.Windows.Application.Current?.MainWindow is { IsVisible: true } main ? main : null);

    private static void DefaultCopy(string text) => System.Windows.Clipboard.SetText(text);

    public ViewPage Create()
    {
        var settings = new AiSettingsViewModel(dependencies.Settings, dependencies.Chat, dependencies.Mcp, dependencies.Diagnostics, DefaultCopy);
        settings.TestCompleted += (succeeded, title, message) => Mosaic.Presentation.Wpf.LightDialogWindow.ShowMessage(Owner(), title, message, Internal.AiLocalization.Localize("Ai.Settings.Test.Close", "知道了"), succeeded);
        settings.EmbeddedView = new Views.AiSettingsView { DataContext = settings };
        var model = new AiChatViewModel(dependencies.Chat, dependencies.Diagnostics, dependencies.Mcp, DefaultCopy, settings);
        var view = new Views.AiChatView { DataContext = model };
        return new ViewPage(view, model);
    }
}

internal sealed class AiSettingsViewFactory(AiUiDependencies dependencies) : IViewFactory
{
    private static System.Windows.Window? Owner() =>
        System.Windows.Application.Current?.Windows.OfType<System.Windows.Window>().FirstOrDefault(window => window.IsVisible && window.IsActive)
        ?? (System.Windows.Application.Current?.MainWindow is { IsVisible: true } main ? main : null);

    public ViewPage Create()
    {
        var model = new AiSettingsViewModel(dependencies.Settings, dependencies.Chat, dependencies.Mcp, dependencies.Diagnostics);
        model.TestCompleted += (succeeded, title, message) => Mosaic.Presentation.Wpf.LightDialogWindow.ShowMessage(Owner(), title, message, Internal.AiLocalization.Localize("Ai.Settings.Test.Close", "知道了"), succeeded);
        var view = new Views.AiSettingsView { DataContext = model };
        return new ViewPage(view, model);
    }
}
