using GhostQuillDM.Accounts;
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
    }

    private static async Task<Results<Ok<AdventureMemoryResponse>, NotFound<ApiError>>> View(long id, MemoryStore store, CancellationToken ct) =>
        await store.ViewAsync(id, Archivist.HookName, ct) is { } memory ? TypedResults.Ok(memory) : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    /// <summary>Drops what the Archivist derived from <see cref="MemoryRebuildRequest.FromRound"/> on (default: everything) and queues those rounds again.</summary>
    private static async Task<Results<Ok<MemoryRebuildResponse>, NotFound<ApiError>, BadRequest<ApiError>>> Rebuild(long id, MemoryRebuildRequest? request,
        Archivist archivist, CancellationToken ct)
    {
        var from = request?.FromRound ?? 0;
        if (from < 0)
        {
            return TypedResults.BadRequest(new ApiError(MemoryErrors.InvalidRound));
        }
        return await archivist.RebuildAsync(id, from, ct) is { } queued
            ? TypedResults.Ok(new MemoryRebuildResponse(queued))
            : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
    }
}
