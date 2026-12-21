using System.Text.Json;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Memory;

/// <summary>
/// The admins' view of an adventure's memory and its rebuild (#17, ADR-0021). Admins only, like every <c>/api/admin</c> route (hosts and players
/// get 403): the memory holds DM-only facts and is built from players' text. The Codex (#22) and host tools come later.
/// </summary>
public static class MemoryEndpoints
{
    public static void MapMemoryEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/adventures").RequireAuthorization(Policies.Admin);
        admin.MapGet("/{id:long}/memory", View);
        admin.MapPost("/{id:long}/memory/rebuild", Rebuild);
        // The host's chapter control (#21, ADR-0027): the open chapter, and "end chapter". Host only (players get not_host).
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapGet("/{id:long}/chapter", (long id, HttpContext http, ChapterService service, CancellationToken ct) =>
            Chapter(service.GetAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPost("/{id:long}/chapter/end", (long id, HttpContext http, ChapterService service, CancellationToken ct) =>
            Chapter(service.EndAsync(AdventureEndpoints.UserId(http), id, ct)));
    }

    private static async Task<Results<Ok<ChapterStatus>, JsonHttpResult<ApiError>>> Chapter(Task<Outcome<ChapterStatus>> outcome)
    {
        var result = await outcome;
        return result.Value is { } status ? TypedResults.Ok(status) : AdventureEndpoints.Problem(result);
    }

    private static async Task<Results<Ok<AdventureMemoryResponse>, NotFound<ApiError>>> View(long id, MemoryStore store, CancellationToken ct) =>
        await store.ViewAsync(id, Archivist.HookName, ct) is { } memory ? TypedResults.Ok(memory) : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    /// <summary>
    /// Drops what the Archivist derived from <see cref="MemoryRebuildRequest.FromRound"/> on (default: everything; earlier if an earlier round's
    /// job was given up) and queues those rounds again. The body is optional; one that is not a JSON object of that shape is
    /// <c>invalid_request</c>, a round below 0 <c>invalid_round</c>.
    /// </summary>
    private static async Task<Results<Ok<MemoryRebuildResponse>, NotFound<ApiError>, BadRequest<ApiError>>> Rebuild(long id, HttpRequest request,
        Archivist archivist, CancellationToken ct)
    {
        MemoryRebuildRequest? body = null;
        if (request.ContentLength is not 0)
        {
            try
            {
                body = await JsonSerializer.DeserializeAsync(request.Body, AppJsonContext.Default.MemoryRebuildRequest, ct);
            }
            catch (JsonException)
            {
                return TypedResults.BadRequest(new ApiError(MemoryErrors.InvalidRequest));
            }
        }
        var from = body?.FromRound ?? 0;
        if (from < 0)
        {
            return TypedResults.BadRequest(new ApiError(MemoryErrors.InvalidRound));
        }
        return await archivist.RebuildAsync(id, from, ct) is { } rebuilt
            ? TypedResults.Ok(rebuilt)
            : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
    }
}
