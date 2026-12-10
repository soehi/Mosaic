using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mosaic.Server.Updates;

/// <summary>
/// Deployment-time client versions read from MOSAIC_CLIENT_RELEASE_MANIFEST.
/// Only version numbers leave the process; the manifest path and any other
/// deployment detail stay server-side.
/// </summary>
internal sealed record ClientRelease(string DesktopVersion, string AndroidVersion, int AndroidVersionCode)
{
    private static readonly Regex VersionPattern = new(
        @"^\d+\.\d+\.\d+$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static ClientRelease? Load(ServerOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        if (options.ClientReleaseManifest is not { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(
                File.ReadAllText(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var desktopVersion = manifest?.Desktop?.Version;
            var androidVersion = manifest?.Android?.Version;
            var versionCode = manifest?.Android?.VersionCode;
            if (desktopVersion is null || !VersionPattern.IsMatch(desktopVersion)
                || androidVersion is null || !VersionPattern.IsMatch(androidVersion)
                || versionCode is not > 0)
            {
                throw new InvalidDataException();
            }

            return new ClientRelease(desktopVersion, androidVersion, versionCode.Value);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(
                "客户端发布清单缺失或无效，更新提示接口将返回 404；服务继续启动。{ErrorType}",
                exception.GetType().Name);
            return null;
        }
    }

    private sealed record Manifest(DesktopManifest? Desktop, AndroidManifest? Android);

    private sealed record DesktopManifest(string? Version);

    private sealed record AndroidManifest(string? Version, int? VersionCode);
}
