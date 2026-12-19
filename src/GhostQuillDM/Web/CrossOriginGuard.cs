namespace GhostQuillDM.Web;

/// <summary>
/// Rejects API requests a browser sent on behalf of another origin (CSRF). The session cookie is SameSite=Lax,
/// which still lets a sibling subdomain (same site, different origin) send it, so the origin is checked explicitly.
/// </summary>
public static class CrossOriginGuard
{
    public const string ErrorCode = "cross_origin_request";

    public static IApplicationBuilder UseCrossOriginGuard(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api") && !IsSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new ApiError(ErrorCode), AppJsonContext.Default.ApiError);
            return;
        }
        await next(context);
    });

    /// <summary>
    /// Uses Fetch Metadata (sent by all current browsers) and falls back to comparing the Origin header with the host.
    /// Requests with neither header come from non-browser clients, which carry no ambient cookies from a victim.
    /// </summary>
    internal static bool IsSameOrigin(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0)
        {
            return site is "same-origin" or "none";
        }

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
