using Android.Appwidget;
using Android.Content;
using Android.Util;
using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.App.Widgets;

internal readonly record struct WidgetViewport(int Rows, int RowHeightPx)
{
    public const string RowHeightExtra = "mosaic.widget.rowHeight";

    public static RemoteViews ForHost(Context context, AppWidgetManager manager, int id, Func<WidgetViewport, RemoteViews> build)
    {
        var options = manager.GetAppWidgetOptions(id);
        var metrics = context.Resources!.DisplayMetrics!;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
#pragma warning disable CA1422
            var sizes = options?.GetParcelableArrayList(AppWidgetManager.OptionAppwidgetSizes);
#pragma warning restore CA1422
            if (sizes is { Count: > 0 })
            {
                var views = new Dictionary<SizeF, RemoteViews>();
                var dimensions = new HashSet<(float Width, float Height)>();
                foreach (var size in sizes.OfType<SizeF>().Take(16))
                {
                    if (dimensions.Add((size.Width, size.Height)))
                        views.Add(size, build(Measure(size.Height, metrics.Density)));
                }
                if (views.Count > 0) return new RemoteViews(views);
            }
        }

        var portrait = Measure(options?.GetInt(AppWidgetManager.OptionAppwidgetMaxHeight, 0) ?? 0, metrics.Density);
        var landscape = Measure(options?.GetInt(AppWidgetManager.OptionAppwidgetMinHeight, 0) ?? 0, metrics.Density);
        return new RemoteViews(build(landscape), build(portrait));
    }

    private static WidgetViewport Measure(float height, float density)
    {
        var layout = WidgetRowGeometry.ForHostSize(height, density);
        return new WidgetViewport(layout.Rows, layout.RowHeightPx);
    }
}
