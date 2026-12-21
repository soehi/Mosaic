using Mosaic.Presentation.Wpf;

namespace Mosaic.Ai.Wpf.Internal;

internal static class AiLocalization
{
    public static string Localize(string key, string fallback) =>
        MosaicLocalizationManager.TryFindResource(key) ?? fallback;
}

internal static class AiLocalizationDictionaries
{
    public static System.Windows.ResourceDictionary Dictionary(bool english)
    {
        var uri = new Uri($"/Mosaic.Ai.Wpf;component/Localization/{(english ? "en" : "zh")}.xaml", UriKind.Relative);
        return (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(uri);
    }
}
