namespace Mosaic.Auth.Core.Internal;

internal static class PairingRequestKeys
{
    public static string Create() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
}
