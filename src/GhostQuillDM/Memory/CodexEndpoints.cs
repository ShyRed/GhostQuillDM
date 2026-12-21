using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Memory;

/// <summary>
/// The Codex (#22, spec §6 Codex and §8, ADR-0030): <c>GET /api/adventures/{id}/codex</c> for the host and the players (<c>?secrets=true</c>, the
/// host's view of everything DM-only, for the host only), and the host's edits under <c>/codex/…</c>: cards (create, edit, notes, unpin; with
/// <c>?secrets=true</c> the card in the answer shows its DM-only notes), chapter summaries by their first round and the synopsis (edit, unpin).
/// Every edit is pinned. Players get <c>not_host</c> on edits, everyone else NotFound.
/// </summary>
public static class CodexEndpoints
{
    public static void MapCodexEndpoints(this IEndpointRouteBuilder app)
    {
        var codex = app.MapGroup("/api/adventures/{id:long}/codex").RequireAuthorization(Policies.Active);
        codex.MapGet("/", (long id, bool? secrets, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.GetAsync(AdventureEndpoints.UserId(http), id, secrets == true, ct)));
        codex.MapPost("/cards", (long id, bool? secrets, CodexCardRequest request, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.CreateCardAsync(AdventureEndpoints.UserId(http), id, request, secrets == true, ct)));
        codex.MapPut("/cards/{cardId:long}", (long id, long cardId, bool? secrets, CodexCardRequest request, HttpContext http, CodexService service,
            CancellationToken ct) => Answer(service.UpdateCardAsync(AdventureEndpoints.UserId(http), id, cardId, request, secrets == true, ct)));
        codex.MapPost("/cards/{cardId:long}/notes", (long id, long cardId, bool? secrets, CodexNoteRequest request, HttpContext http, CodexService service,
            CancellationToken ct) => Answer(service.AddNoteAsync(AdventureEndpoints.UserId(http), id, cardId, request, secrets == true, ct)));
        codex.MapPost("/cards/{cardId:long}/unpin", (long id, long cardId, bool? secrets, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UnpinCardAsync(AdventureEndpoints.UserId(http), id, cardId, secrets == true, ct)));
        // A chapter is named by its first round: a rebuild keeps pinned chapters and drops the others, so numbers shift while chapters close again.
        codex.MapPut("/chapters/{firstRound:int}", (long id, int firstRound, CodexTextRequest request, HttpContext http, CodexService service,
            CancellationToken ct) => Answer(service.SetChapterAsync(AdventureEndpoints.UserId(http), id, firstRound, request, ct)));
        codex.MapPost("/chapters/{firstRound:int}/unpin", (long id, int firstRound, HttpContext http, CodexService service, CancellationToken ct) =>
            Answer(service.UnpinChapterAsync(AdventureEndpoints.UserId(http), id, firstRound, ct)));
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
