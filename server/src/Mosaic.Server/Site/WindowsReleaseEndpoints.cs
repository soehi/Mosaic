namespace Mosaic.Server.Site;

internal static class WindowsReleaseEndpoints
{
    public static void MapWindowsRelease(this WebApplication app, WindowsRelease? release)
    {
        if (release is null)
        {
            return;
        }

        // 官网下载按钮直连本端点：文件名取清单里的 MSI 名，支持断点续传与范围请求。
        app.MapGet("/download/windows.msi", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-cache";
            return Results.File(release.InstallerPath, "application/octet-stream", release.FileName, enableRangeProcessing: true);
        });
    }
}
