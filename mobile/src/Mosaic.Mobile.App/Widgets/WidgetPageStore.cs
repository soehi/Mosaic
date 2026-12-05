using Android.Content;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Stores whether each widget instance shows archived tasks.</summary>
internal static class WidgetPageStore
{
    private const string PreferencesName = "mosaic_widget_page";
    private const string ArchivedPrefix = "archived_";

    public static bool IsArchived(Context context, int widgetId) =>
        context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)
            ?.GetBoolean(Key(widgetId), false) ?? false;

    public static bool ToggleArchived(Context context, int widgetId)
    {
        var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
        if (preferences is null) return false;
        var editor = preferences.Edit();
        var key = Key(widgetId);
        var archived = !preferences.GetBoolean(key, false);
        editor?.PutBoolean(key, archived)?.Commit();
        return archived;
    }

    public static void Remove(Context context, int widgetId) =>
        context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)?.Edit()?.Remove(Key(widgetId))?.Apply();

    private static string Key(int widgetId) => ArchivedPrefix + widgetId.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
