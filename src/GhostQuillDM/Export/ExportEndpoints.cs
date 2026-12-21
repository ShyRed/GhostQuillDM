using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace GhostQuillDM.Export;

/// <summary>
/// The export (#26, spec §11, ADR-0031) as a download: <c>GET /api/adventures/{id}/export/markdown</c> and <c>…/json</c> for the host (players
/// <c>not_host</c>, everyone else NotFound), <c>GET /api/admin/adventures/{id}/export/markdown</c> and <c>…/json</c> for admins. Each answers with
/// the file as an attachment, named in ASCII and in the title's own letters, never cached: the JSON holds the campaign bible and every secret. Any
/// other format is no route (404).
/// </summary>
public static class ExportEndpoints
{
    public static void MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        var host = app.MapGroup("/api/adventures/{id:long}/export").RequireAuthorization(Policies.Active);
        var admin = app.MapGroup("/api/admin/adventures/{id:long}/export").RequireAuthorization(Policies.Admin);
        foreach (var (path, format) in new[] { ("/markdown", ExportFormat.Markdown), ("/json", ExportFormat.Json) })
        {
            host.MapGet(path, (long id, HttpContext http, ExportService service, CancellationToken ct) => HostAsync(id, format, http, service, ct));
            admin.MapGet(path, (long id, HttpContext http, ExportService service, CancellationToken ct) => AdminAsync(id, format, http, service, ct));
        }
    }

    private static async Task<Results<FileContentHttpResult, JsonHttpResult<ApiError>>> HostAsync(long id, ExportFormat format, HttpContext http,
        ExportService service, CancellationToken ct)
    {
        var outcome = await service.HostAsync(AdventureEndpoints.UserId(http), id, format, ct);
        if (outcome.Value is { } file)
        {
            return Download(http, file);
        }
        return AdventureEndpoints.Problem(outcome);
    }

    private static async Task<Results<FileContentHttpResult, JsonHttpResult<ApiError>>> AdminAsync(long id, ExportFormat format, HttpContext http,
        ExportService service, CancellationToken ct)
    {
        if (await service.ExportAsync(id, format, ct) is { } file)
        {
            return Download(http, file);
        }
        return AdventureEndpoints.Problem(Outcome<ExportFile>.NotFound());
    }

    /// <summary>The file as an attachment: <c>filename</c> in ASCII for every client, <c>filename*</c> (UTF-8) in the title's letters when they differ.</summary>
    private static Results<FileContentHttpResult, JsonHttpResult<ApiError>> Download(HttpContext http, ExportFile file)
    {
        var disposition = new ContentDispositionHeaderValue("attachment") { FileName = file.Name };
        if (file.NameStar is { } star)
        {
            disposition.FileNameStar = star;
        }
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(file.Content, file.ContentType);
    }
}
