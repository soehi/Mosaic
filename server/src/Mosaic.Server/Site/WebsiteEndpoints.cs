using System.Collections.Frozen;

namespace Mosaic.Server.Site;

/// <summary>
/// Serves the static landing site embedded into the server assembly at
/// <c>site/index.html</c> and <c>site/assets/*</c>. The files come from the
/// repository's <c>website/</c> directory at build time, so the runtime does not
/// depend on a filesystem layout or a separate static-file host.
/// </summary>
public static class WebsiteEndpoints
{
    private const string IndexResource = "site/index.html";
    private const string AssetsPrefix = "site/assets/";

    private static readonly FrozenDictionary<string, string> AssetContentTypes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".css"] = "text/css",
            [".js"] = "text/javascript",
            [".svg"] = "image/svg+xml",
            [".png"] = "image/png",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static void MapWebsiteEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        // Routing treats "/download" and "/download/" as the same pattern, but
        // the browser keeps the requested path as the base URL. The page uses
        // relative asset URLs, so "/download" would resolve them to "/assets/*".
        // Redirect to the canonical trailing-slash path before serving the page.
        // No catch-all route is registered: every other path keeps falling
        // through to the existing endpoints.
        app.MapGet("/download", ServeLanding);
        app.MapGet("/download/assets/{file}", ServeAsset);
    }

    private static IResult ServeLanding(HttpContext http)
    {
        if (http.Request.Path.Value is { } path && !path.EndsWith('/'))
        {
            return Results.Redirect("/download/", permanent: true);
        }

        return ServeIndex(http);
    }

    private static IResult ServeIndex(HttpContext http)
    {
        var content = ReadResource(IndexResource);
        if (content is null)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "no-cache";
        return Results.Bytes(content, "text/html; charset=utf-8");
    }

    private static IResult ServeAsset(HttpContext http, string file)
    {
        // Resource lookup never leaves site/assets: reject separators and any
        // dot-segment before touching the manifest resource table.
        if (file.Length == 0 || file.Contains('/') || file.Contains('\\')
            || file.Contains("..", StringComparison.Ordinal))
        {
            return Results.NotFound();
        }

        if (!AssetContentTypes.TryGetValue(Path.GetExtension(file), out var contentType))
        {
            return Results.NotFound();
        }

        var content = ReadResource(AssetsPrefix + file);
        if (content is null)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "public,max-age=3600";
        return Results.Bytes(content, contentType);
    }

    private static byte[]? ReadResource(string name)
    {
        using var stream = typeof(WebsiteEndpoints).Assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
