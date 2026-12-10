namespace Mosaic.Server.Updates;

internal static class UpdateEndpoints
{
    public static void MapUpdateEndpoints(this WebApplication app, ClientRelease? release)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Public, unauthenticated version probe for desktop and Android startup
        // checks. It intentionally exposes no download URL, file name or token.
        app.MapGet("/v1/updates/latest", (HttpContext http) =>
        {
            if (release is null)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "no-cache";
            return Results.Json(new
            {
                desktop = new { version = release.DesktopVersion },
                android = new { version = release.AndroidVersion, versionCode = release.AndroidVersionCode },
            });
        });
    }
}
