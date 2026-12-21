using System.Security.Cryptography;
using System.Text.Json;

namespace Mosaic.Server.Site;

/// <summary>
/// Windows 桌面安装包发布清单（deploy/windows/release.json）：把 MSI、大小与 SHA-256 一起放进镜像，
/// 由 GET /download/windows.msi 供官网下载按钮使用。清单缺失、文件大小或摘要不符时禁用下载，避免发出损坏或错版安装包。
/// </summary>
internal sealed record WindowsRelease(string InstallerPath, string FileName, string Sha256, long Size)
{
    public static WindowsRelease? Load(ServerOptions options, ILogger logger)
    {
        if (options.WindowsReleaseManifest is not { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            var manifestPath = Path.GetFullPath(path);
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest?.File is not { Length: > 0 } file || !IsSha256(manifest.Sha256) || manifest.Size <= 0)
            {
                throw new InvalidDataException();
            }

            if (Path.GetFileName(file) != file || file.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException();
            }

            var installerPath = Path.GetFullPath(file, Path.GetDirectoryName(manifestPath)!);
            var info = new FileInfo(installerPath);
            if (!info.Exists || info.Length != manifest.Size)
            {
                throw new InvalidDataException();
            }

            using var stream = File.OpenRead(installerPath);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException();
            }

            return new WindowsRelease(installerPath, file, manifest.Sha256!.ToUpperInvariant(), manifest.Size);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning("Windows 安装包发布清单无效，桌面版下载已禁用。{ErrorType}", exception.GetType().Name);
            return null;
        }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private sealed record Manifest(string? File, string? Sha256, long Size);
}
