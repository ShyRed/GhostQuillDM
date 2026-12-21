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
            host.MapGet($"/{format}", (long id, HttpContext http, ExportService service, CancellationToken ct) => HostAsync(id, format, http, service, ct));
            admin.MapGet($"/{format}", (long id, HttpContext http, ExportService service, CancellationToken ct) => AdminAsync(id, format, http, service, ct));
        }
    }

    private static async Task<Results<FileContentHttpResult, JsonHttpResult<ApiError>>> HostAsync(long id, string format, HttpContext http,
        ExportService service, CancellationToken ct)
    {
        var outcome = await service.HostAsync(AdventureEndpoints.UserId(http), id, format, ct);
        if (outcome.Value is { } file)
        {
            return Download(http, file);
        }
        return AdventureEndpoints.Problem(outcome);
    }

    private static async Task<Results<FileContentHttpResult, JsonHttpResult<ApiError>>> AdminAsync(long id, string format, HttpContext http,
        ExportService service, CancellationToken ct)
    {
        if (await service.AdminAsync(id, format, ct) is { } file)
        {
            return Download(http, file);
        }
        return AdventureEndpoints.Problem(Outcome<ExportFile>.NotFound());
    }

    private static Results<FileContentHttpResult, JsonHttpResult<ApiError>> Download(HttpContext http, ExportFile file)
    {
        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(file.Content, file.ContentType, file.Name);
    }
}
