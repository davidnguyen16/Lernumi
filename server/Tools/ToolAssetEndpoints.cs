using System.Security.Cryptography;
using Lernumi.Api.Infrastructure;
using Lernumi.Api.Workspaces;

namespace Lernumi.Api.Tools;

public static class ToolAssetEndpoints
{
    public static WebApplication UseToolOriginBoundary(this WebApplication app)
    {
        var runtime = app.Configuration["TOOL_RUNTIME_ORIGIN"] ?? "http://127.0.0.1:8000";
        var platform = app.Configuration["FRONTEND_URL"] ?? "http://localhost:3000";
        var runtimeHost = Uri.TryCreate(runtime, UriKind.Absolute, out var runtimeUri) ? runtimeUri.Host.TrimEnd('.') : null;
        var platformHost = Uri.TryCreate(platform, UriKind.Absolute, out var platformUri) ? platformUri.Host.TrimEnd('.') : null;
        if (string.IsNullOrEmpty(runtimeHost) || string.Equals(runtimeHost, platformHost, StringComparison.OrdinalIgnoreCase)) return app;
        app.Use(async (context, next) =>
        {
            if (string.Equals(context.Request.Host.Host.TrimEnd('.'), runtimeHost, StringComparison.OrdinalIgnoreCase))
            {
                var path = context.Request.Path;
                var value = path.Value?.TrimEnd('/');
                var allowed = path.StartsWithSegments("/tools", out var assetPath) && assetPath.HasValue ||
                    value is "/tool-runtime/bootstrap" or "/up" ||
                    path.StartsWithSegments("/api/tool/v1", out var apiPath) && apiPath.HasValue &&
                        !string.Equals(value, "/api/tool/v1/sessions", StringComparison.OrdinalIgnoreCase);
                if (!allowed) throw HttpApi.Missing();
            }
            await next(context);
        });
        return app;
    }

    internal static void MapToolAssets(this WebApplication app)
    {
        app.MapGet("/tool-runtime/bootstrap", Bootstrap);
        app.MapGet("/tools/{toolCode}/{version:guid}/{**assetPath}", Asset);
    }

    private static IResult Bootstrap(HttpContext context, ToolRuntimeService runtime)
    {
        AssertRuntimeOrigin(context.Request, runtime);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        CommonHeaders(context.Response);
        context.Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; script-src 'nonce-{nonce}'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        return Results.Content($$$"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Open Lernumi tool</title>
            <body><p id="status">Opening your tool…</p><script nonce="{{{nonce}}}">
            (async () => {
              const credentials = new URLSearchParams(location.hash.slice(1));
              const token = credentials.get('lernumi_token');
              history.replaceState(null, '', location.pathname);
              try {
                if (!token || credentials.get('lernumi_api') !== 'v1') throw new Error('Launch this tool from Lernumi to continue.');
                const response = await fetch('/api/tool/v1/runtime-auth', {method:'POST',credentials:'same-origin',headers:{Authorization:'Bearer '+token,Accept:'application/json'}});
                const result = await response.json();
                if (!response.ok) throw new Error(result.error?.message || 'The tool session is unavailable.');
                if (typeof result.runtimePath !== 'string' || !result.runtimePath.startsWith('/tools/')) throw new Error('The runtime path is invalid.');
                const target = new URL(result.runtimePath, location.origin);
                if (target.origin !== location.origin) throw new Error('The runtime origin is invalid.');
                target.hash = new URLSearchParams({lernumi_token:token,lernumi_api:'v1'}).toString();
                location.replace(target.href);
              } catch (error) { document.getElementById('status').textContent = error.message || 'The tool could not be opened.'; }
            })();
            </script></body></html>
            """, "text/html; charset=utf-8");
    }

    private static async Task<IResult> Asset(string toolCode, Guid version, string? assetPath, HttpContext context, ToolRuntimeService runtime, LocalStorage storage)
    {
        AssertRuntimeOrigin(context.Request, runtime);
        var session = await runtime.Resolve(context.Request, allowCookie: true);
        if (session.Tool.Code != toolCode || session.ToolVersionId != version)
            throw new ToolApiException("NOT_FOUND", "This asset is outside the authorized tool version.", 404);
        var path = string.IsNullOrEmpty(assetPath) ? session.Version?.EntryPath : assetPath;
        if (path is null || !ToolPackageService.SafePath(path))
            throw new ToolApiException("NOT_FOUND", "Asset not found.", 404);
        var prefix = session.Version?.StoragePrefix;
        if (prefix is null || !ToolPackageService.SafePath(prefix))
            throw new ToolApiException("NOT_FOUND", "Tool package not found.", 404);
        var fullPath = storage.FilePath($"{prefix}/{path}");
        if (!File.Exists(fullPath)) throw new ToolApiException("NOT_FOUND", "Asset not found.", 404);

        CommonHeaders(context.Response);
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; " +
            "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; " +
            "frame-src 'none'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'none'";
        return Results.File(fullPath, MimeType(path));
    }

    private static void CommonHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static void AssertRuntimeOrigin(HttpRequest request, ToolRuntimeService runtime)
    {
        if (!runtime.IsRuntimeOrigin(request))
            throw new ToolApiException("AUTHORIZATION_FORBIDDEN", "Tool packages are served only on the dedicated runtime origin.", 403);
    }

    private static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" or ".map" => "application/json",
        ".wasm" => "application/wasm",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };
}
