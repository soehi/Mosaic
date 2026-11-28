using Mosaic.Storage.Contracts;
namespace Mosaic.Tasks.Sqlite.Internal;
internal static class SqlRowSyncExtensions
{
    public static string? NullableString(this SqlRow row, string name)
    {
        for (var i = 0; i < row.Names.Count; i++) if (row.Names[i] == name) return (string?)row.Value(i);
        return null;
    }
}
