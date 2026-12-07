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
        // Endpoint routing already treats /download/ as the same route as
        // /download, so a second pattern would be ambiguous. No catch-all route
        // is registered: every other path keeps falling through to the existing
        // endpoints.
        app.MapGet("/download", ServeIndex);
        app.MapGet("/download/assets/{file}", ServeAsset);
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
