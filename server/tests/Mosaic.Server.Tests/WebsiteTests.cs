using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Mosaic.Server.Tests;

public sealed class WebsiteTests
{
    private static readonly byte[] ReleaseContents = "仅测试发布清单字段"u8.ToArray();
    private static readonly string ReleaseSha256 = Convert.ToHexString(SHA256.HashData(ReleaseContents));
    private static readonly byte[] InstallerContents = "仅测试 Windows 安装包"u8.ToArray();
    private static readonly string InstallerSha256 = Convert.ToHexString(SHA256.HashData(InstallerContents));

    [Fact]
    public async Task Download_page_without_trailing_slash_redirects_to_canonical_path()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/download");
        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal("/download/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Download_page_with_trailing_slash_also_returns_the_index()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/download/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Mosaic", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Css_asset_is_served_with_the_text_css_content_type()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/download/assets/site.css");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.Public);
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl?.MaxAge);
        Assert.NotEmpty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_asset_returns_not_found()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/download/assets/missing.css");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Release_manifest_exposes_only_the_published_fields()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureRelease, https: true);
        using var response = await host.GetAsync("/device/release.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await TestServerHost.JsonAsync(response);
        Assert.Equal("app.mosaic.tasks", body.GetProperty("package").GetString());
        Assert.Equal("test.apk", body.GetProperty("apk").GetString());
        Assert.Equal(new string('A', 64), body.GetProperty("certificateSha256").GetString());
        Assert.Equal(ReleaseSha256, body.GetProperty("sha256").GetString());
        Assert.Equal(4, body.EnumerateObject().Count());
    }

    [Fact]
    public async Task Release_manifest_is_not_found_without_a_release()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/device/release.json");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Root_still_identifies_the_service_and_advertises_the_download_page()
    {
        await using var host = await TestServerHost.StartAsync();
        using var response = await host.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await TestServerHost.JsonAsync(response);
        Assert.Equal("mosaic-server", body.GetProperty("service").GetString());
        Assert.Equal("/download/", body.GetProperty("download").GetString());
    }

    [Fact]
    public async Task Windows_installer_download_serves_the_manifest_file()
    {
        await using var host = await TestServerHost.StartAsync(ConfigureWindowsRelease);
        using var response = await host.GetAsync("/download/windows.msi");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InstallerContents, await response.Content.ReadAsByteArrayAsync());
        Assert.Contains("Mosaic-0.19.41-win-x64.msi", response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Windows_installer_download_is_unavailable_without_a_valid_manifest()
    {
        await using (var host = await TestServerHost.StartAsync())
        {
            using var missing = await host.GetAsync("/download/windows.msi");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        await using var broken = await TestServerHost.StartAsync(options =>
        {
            ConfigureWindowsRelease(options);
            options.WindowsReleaseManifest = Path.Combine(options.DataDirectory, "bad-windows.json");
            File.WriteAllText(options.WindowsReleaseManifest, JsonSerializer.Serialize(new
            {
                file = "Mosaic-0.19.41-win-x64.msi", size = InstallerContents.Length, sha256 = new string('0', 64),
            }));
        });
        using var rejected = await broken.GetAsync("/download/windows.msi");
        Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
    }

    private static void ConfigureWindowsRelease(ServerOptions options)
    {
        File.WriteAllBytes(Path.Combine(options.DataDirectory, "Mosaic-0.19.41-win-x64.msi"), InstallerContents);
        options.WindowsReleaseManifest = Path.Combine(options.DataDirectory, "windows.json");
        File.WriteAllText(options.WindowsReleaseManifest, JsonSerializer.Serialize(new
        {
            file = "Mosaic-0.19.41-win-x64.msi", size = InstallerContents.Length, sha256 = InstallerSha256,
        }));
    }

    private static void ConfigureRelease(ServerOptions options)
    {
        File.WriteAllBytes(Path.Combine(options.DataDirectory, "test.apk"), ReleaseContents);
        options.PublicUrl = "https://mosaic.test";
        options.MobileReleaseManifest = Path.Combine(options.DataDirectory, "mobile.json");
        File.WriteAllText(options.MobileReleaseManifest, JsonSerializer.Serialize(new
        {
            apk = "test.apk", package = "app.mosaic.tasks",
            sha256 = ReleaseSha256, certificateSha256 = new string('A', 64),
        }));
    }
}
