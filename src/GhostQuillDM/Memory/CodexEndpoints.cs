using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Memory;

/// <summary>
/// The Codex (#22, spec §6 Codex and §8, ADR-0030): <c>GET /api/adventures/{id}/codex</c> for the host and the players (<c>?secrets=true</c>, the
/// host's view of everything DM-only, for the host only), and the host's edits under <c>/codex/…</c>: cards (create, edit, notes, unpin), chapter
/// summaries and the synopsis (edit, unpin). Every edit is pinned. Players get <c>not_host</c> on edits, everyone else NotFound.
/// </summary>
public static class CodexEndpoints
{
    public static void MapCodexEndpoints(this IEndpointRouteBuilder app)
    {
        var codex = app.MapGroup("/api/adventures/{id:long}/codex").RequireAuthorization(Policies.Active);
        codex.MapGet("/", (long id, bool? secrets, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.GetAsync(AdventureEndpoints.UserId(http), id, secrets == true, ct)));
        codex.MapPost("/cards", (long id, CodexCardRequest request, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.CreateCardAsync(AdventureEndpoints.UserId(http), id, request, ct)));
        codex.MapPut("/cards/{cardId:long}", (long id, long cardId, CodexCardRequest request, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UpdateCardAsync(AdventureEndpoints.UserId(http), id, cardId, request, ct)));
        codex.MapPost("/cards/{cardId:long}/notes", (long id, long cardId, CodexNoteRequest request, HttpContext http, CodexService service,
            CancellationToken ct) => Answer(service.AddNoteAsync(AdventureEndpoints.UserId(http), id, cardId, request, ct)));
        codex.MapPost("/cards/{cardId:long}/unpin", (long id, long cardId, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UnpinCardAsync(AdventureEndpoints.UserId(http), id, cardId, ct)));
        codex.MapPut("/chapters/{number:int}", (long id, int number, CodexTextRequest request, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.SetChapterAsync(AdventureEndpoints.UserId(http), id, number, request, ct)));
        codex.MapPost("/chapters/{number:int}/unpin", (long id, int number, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UnpinChapterAsync(AdventureEndpoints.UserId(http), id, number, ct)));
        codex.MapPut("/synopsis", (long id, CodexTextRequest request, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.SetSynopsisAsync(AdventureEndpoints.UserId(http), id, request, ct)));
        codex.MapPost("/synopsis/unpin", (long id, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UnpinSynopsisAsync(AdventureEndpoints.UserId(http), id, ct)));
    }

    private static async Task<Results<Ok<T>, JsonHttpResult<ApiError>>> Answer<T>(Task<Outcome<T>> outcome)
    {
        var result = await outcome;
        return result.Failure == Failure.None && result.Value is { } value ? TypedResults.Ok(value) : AdventureEndpoints.Problem(result);
    }
}
