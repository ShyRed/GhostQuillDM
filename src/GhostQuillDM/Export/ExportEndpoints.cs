using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Export;

/// <summary>
/// The export (#26, spec §11, ADR-0031) as a download: <c>GET /api/adventures/{id}/export/markdown</c> and <c>…/json</c> for the host (players
/// <c>not_host</c>, everyone else NotFound), <c>GET /api/admin/adventures/{id}/export/markdown</c> and <c>…/json</c> for admins. Each answers with
/// the file as an attachment, never cached: the JSON holds the campaign bible and every secret.
/// </summary>
public static class ExportEndpoints
{
    public static void MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        var host = app.MapGroup("/api/adventures/{id:long}/export").RequireAuthorization(Policies.Active);
        var admin = app.MapGroup("/api/admin/adventures/{id:long}/export").RequireAuthorization(Policies.Admin);
        foreach (var format in new[] { ExportService.Markdown, ExportService.Json })
        {
            host.MapGet($"/{format}", async (long id, HttpContext http, ExportService service, CancellationToken ct) =>
            {
                var outcome = await service.HostAsync(AdventureEndpoints.UserId(http), id, format, ct);
                return outcome.Value is { } file ? Download(http, file) : (Results<FileContentHttpResult, JsonHttpResult<ApiError>>)AdventureEndpoints.Problem(outcome);
            });
            admin.MapGet($"/{format}", async (long id, HttpContext http, ExportService service, CancellationToken ct) =>
                await service.AdminAsync(id, format, ct) is { } file
                    ? Download(http, file)
                    : (Results<FileContentHttpResult, JsonHttpResult<ApiError>>)AdventureEndpoints.Problem(Outcome<ExportFile>.NotFound()));
        }
    }

    private static Results<FileContentHttpResult, JsonHttpResult<ApiError>> Download(HttpContext http, ExportFile file)
    {
        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(file.Content, file.ContentType, file.Name);
    }
}
