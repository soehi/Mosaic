namespace Mosaic.Mobile.Core.Auth;

/// <summary>
/// The only link shape a phone may pair with. Both the App Link handler and
/// the in-app scanner normalize to <c>/device/mobile/connect#&lt;reference&gt;</c>;
/// the download landing page (<c>/device/mobile#&lt;reference&gt;</c>) is accepted
/// because it carries the same 43-character reference in its fragment.
/// </summary>
public static class PairingLink
{
    public const int ReferenceLength = 43;

    public const string ConnectPath = "/device/mobile/connect";

    public const string DownloadPath = "/device/mobile";

    public static bool TryNormalize(string? raw, string expectedHost, out string canonicalUrl, out string reference)
    {
        canonicalUrl = string.Empty;
        reference = string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(expectedHost))
        {
            return false;
        }

        var value = raw.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || !string.Equals(uri.IdnHost, expectedHost.Trim(), StringComparison.OrdinalIgnoreCase)
            || uri.Query.Length != 0
            || uri.AbsolutePath is not (ConnectPath or DownloadPath)
            || uri.Fragment is not { Length: ReferenceLength + 1 } fragment
            || fragment[0] != '#'
            || !IsReference(fragment[1..]))
        {
            return false;
        }

        reference = fragment[1..];
        canonicalUrl = "https://" + uri.IdnHost.ToLowerInvariant() + ConnectPath + "#" + reference;
        return true;
    }

    public static bool IsReference(string value) =>
        value.Length == ReferenceLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
