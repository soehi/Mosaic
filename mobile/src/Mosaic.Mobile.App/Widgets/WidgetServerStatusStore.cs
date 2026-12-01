using Android.Content;
using Android.Net;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Persists the last confirmed server reachability across process restarts.</summary>
internal static class WidgetServerStatusStore
{
    private const string PreferencesName = "mosaic_widget_server_status";
    private const string ConnectedKey = "connected";
    private const string KnownKey = "known";

    public static void Remember(Context context, CardModel model)
    {
        if (model.ServerReachable is not { } connected) return;
        var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
        var editor = preferences?.Edit();
        if (editor is null) return;
        editor.PutBoolean(ConnectedKey, connected);
        editor.PutBoolean(KnownKey, true);
        editor.Apply();
    }

    public static void Reset(Context context) =>
        context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)?.Edit()?.Clear()?.Apply();

    public static bool? Read(Context context)
    {
        if (context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager && manager.ActiveNetwork is null)
        {
            return false;
        }

        var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private);
        if (preferences?.GetBoolean(KnownKey, false) != true) return null;
        return preferences.GetBoolean(ConnectedKey, false);
    }
}
