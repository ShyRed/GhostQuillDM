using Microsoft.Extensions.FileProviders;

namespace GhostQuillDM.Web;

/// <summary>Serves the web UI embedded in the executable (ADR-0005) and sets security headers.</summary>
public static class WebUi
{
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; " +
        "object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var headers = context.Response.Headers;
        headers["Content-Security-Policy"] = ContentSecurityPolicy;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        await next(context);
    });

    public static IApplicationBuilder UseWebUi(this IApplicationBuilder app, GhostQuillOptions options)
    {
        IFileProvider files = string.IsNullOrWhiteSpace(options.WwwrootDirectory)
            ? new ManifestEmbeddedFileProvider(typeof(WebUi).Assembly, "wwwroot")
            : new PhysicalFileProvider(Path.GetFullPath(options.WwwrootDirectory));

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            // No fingerprinting on embedded files: always revalidate (cheap thanks to ETag / Last-Modified).
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
        });
        return app;
    }
}
