using System.Globalization;

namespace Mosaic.Auth.Core.Internal;

// Update checks compare only the numeric major.minor.patch core. Build metadata ("+…") and
// pre-release suffixes ("-…") never influence whether a release counts as newer.
internal static class AppVersionRules
{
    public static bool IsNewer(string? candidate, string? current) =>
        TryParse(candidate, out var left) && TryParse(current, out var right) && Compare(left, right) > 0;

    private static bool TryParse(string? value, out (int Major, int Minor, int Patch) version)
    {
        version = default;
        var text = (value ?? string.Empty).Trim();
        var plus = text.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0) text = text[..plus];
        var dash = text.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0) text = text[..dash];
        var parts = text.Split('.');
        if (parts.Length < 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return false;
        version = (major, minor, patch);
        return true;
    }

    private static int Compare((int Major, int Minor, int Patch) left, (int Major, int Minor, int Patch) right) =>
        left.Major != right.Major ? left.Major.CompareTo(right.Major)
        : left.Minor != right.Minor ? left.Minor.CompareTo(right.Minor)
        : left.Patch.CompareTo(right.Patch);
}
