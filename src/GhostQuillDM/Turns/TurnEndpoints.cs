using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Turns;

public static class TurnEndpoints
{
    public static void MapTurnEndpoints(this IEndpointRouteBuilder app)
    {
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapPost("/{id:long}/start", (long id, HttpContext http, LifecycleService service, CancellationToken ct) =>
            Details(service.StartAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPost("/{id:long}/pause", (long id, HttpContext http, LifecycleService service, CancellationToken ct) =>
            Details(service.PauseAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPost("/{id:long}/resume", (long id, HttpContext http, LifecycleService service, CancellationToken ct) =>
            Details(service.ResumeAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPost("/{id:long}/finish", (long id, HttpContext http, LifecycleService service, CancellationToken ct) =>
            Details(service.FinishAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapGet("/{id:long}/bible", GetBible);
        adventures.MapPut("/{id:long}/bible", UpdateBible);
        adventures.MapGet("/{id:long}/round", (long id, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.GetRoundAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPut("/{id:long}/action", (long id, ActionRequest request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.SubmitAsync(AdventureEndpoints.UserId(http), id, request, ct)));
        adventures.MapPost("/{id:long}/turn", (long id, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.ForceTurnAsync(AdventureEndpoints.UserId(http), id, ct)));
    }

    private static async Task<Results<Ok<RoundResponse>, JsonHttpResult<ApiError>>> Round(Task<Outcome<RoundResponse>> outcome)
    {
        var result = await outcome;
        return result.Value is { } round ? TypedResults.Ok(round) : AdventureEndpoints.Problem(result);
    }

    private static async Task<Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>>> Details(Task<Outcome<AdventureDetails>> outcome)
    {
        var result = await outcome;
        return result.Value is { } details ? TypedResults.Ok(AdventureResponse.From(details)) : AdventureEndpoints.Problem(result);
    }

    private static async Task<Results<Ok<BibleResponse>, JsonHttpResult<ApiError>>> GetBible(
        long id, HttpContext http, LifecycleService service, CancellationToken ct) =>
        Bible(await service.GetBibleAsync(AdventureEndpoints.UserId(http), id, ct));

    private static async Task<Results<Ok<BibleResponse>, JsonHttpResult<ApiError>>> UpdateBible(
        long id, BibleUpdateRequest request, HttpContext http, LifecycleService service, CancellationToken ct) =>
        Bible(await service.UpdateBibleAsync(AdventureEndpoints.UserId(http), id, request.Text, ct));

    private static Results<Ok<BibleResponse>, JsonHttpResult<ApiError>> Bible(Outcome<BibleResponse> outcome) =>
        outcome.Value is { } bible ? TypedResults.Ok(bible) : AdventureEndpoints.Problem(outcome);
}
