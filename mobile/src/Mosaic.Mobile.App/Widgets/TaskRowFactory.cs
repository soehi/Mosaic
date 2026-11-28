using Mosaic.Mobile.Core.Cards;
using Mosaic.Mobile.Core.Projection;

namespace Mosaic.Mobile.App.Widgets;

/// <summary>Every row reads the same owner-qualified SQLite projection, never legacy preferences.</summary>
public static class TaskRowReader
{
    public static async Task<IReadOnlyList<SyncedTask>> LoadAsync(WidgetTaskGroup group, CancellationToken cancellationToken) =>
        await MobileServices.Kernel.ReadTasksAsync(group, 100, cancellationToken).ConfigureAwait(false);
}
