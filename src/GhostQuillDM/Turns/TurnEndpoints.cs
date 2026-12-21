using System.Globalization;
using System.Threading.RateLimiting;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;

namespace GhostQuillDM.Turns;

public static class TurnEndpoints
{
    /// <summary>
    /// Rate limit for submitting and editing actions, and the host's regenerating and editing DM turns, per signed-in user (all adventures
    /// together).
    /// </summary>
    public const string ActionRateLimit = "actions";

    public static void AddActionRateLimit(this RateLimiterOptions options, int actionsPerMinute) =>
        options.AddPolicy(ActionRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
            AccountService.UserId(context.User)?.ToString(CultureInfo.InvariantCulture) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = actionsPerMinute, Window = TimeSpan.FromMinutes(1) }));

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
        // The turn deadline (#12): the host may set or clear it in every state but Finished.
        adventures.MapPut("/{id:long}/turn-deadline", (long id, TurnDeadlineRequest request, HttpContext http, LifecycleService service,
            CancellationToken ct) => Details(service.SetTurnDeadlineAsync(AdventureEndpoints.UserId(http), id, request.Seconds, ct)));
        adventures.MapGet("/{id:long}/bible", GetBible);
        adventures.MapPut("/{id:long}/bible", UpdateBible);
        // The host's early warning (#19): the adventure's own smallest usable context against its provider's.
        adventures.MapGet("/{id:long}/dm-context", ContextCheck);
        adventures.MapGet("/{id:long}/round", (long id, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.GetRoundAsync(AdventureEndpoints.UserId(http), id, ct)));
        adventures.MapPut("/{id:long}/action", (long id, ActionRequest request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.SubmitAsync(AdventureEndpoints.UserId(http), id, request, ct))).RequireRateLimiting(ActionRateLimit);
        adventures.MapPut("/{id:long}/action/condensed", (long id, CondensedRequest request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.CondenseAsync(AdventureEndpoints.UserId(http), id, request, ct))).RequireRateLimiting(ActionRateLimit);
        adventures.MapGet("/{id:long}/rounds/{round:int}/condensed", CondensedOfRound);
        // The server's dice (#13): the player rolls for a check request of the turn before.
        adventures.MapPost("/{id:long}/roll", (long id, RollRequest request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.RollAsync(AdventureEndpoints.UserId(http), id, request, ct))).RequireRateLimiting(ActionRateLimit);
        adventures.MapPost("/{id:long}/turn", (long id, ForceTurnRequest? request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.ForceTurnAsync(AdventureEndpoints.UserId(http), id, request?.Round, ct)));
        // The edit window (#10): the host regenerates or edits the latest DM turn until the next round's first action.
        adventures.MapPost("/{id:long}/turn/regenerate", (long id, RegenerateRequest? request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.RegenerateAsync(AdventureEndpoints.UserId(http), id, request?.Round, ct))).RequireRateLimiting(ActionRateLimit);
        adventures.MapPut("/{id:long}/turn", (long id, TurnEditRequest request, HttpContext http, PlayService service, CancellationToken ct) =>
            Round(service.EditTurnAsync(AdventureEndpoints.UserId(http), id, request, ct))).RequireRateLimiting(ActionRateLimit);
    }

    private static async Task<Results<Ok<RoundResponse>, JsonHttpResult<ApiError>>> Round(Task<Outcome<RoundResponse>> outcome)
    {
        var result = await outcome;
        return result.Value is { } round ? TypedResults.Ok(round) : AdventureEndpoints.Problem(result);
    }

    private static async Task<Results<Ok<DmContextCheck>, JsonHttpResult<ApiError>>> ContextCheck(long id, HttpContext http, PlayService service,
        CancellationToken ct)
    {
        var result = await service.ContextCheckAsync(AdventureEndpoints.UserId(http), id, ct);
        return result.Value is { } check ? TypedResults.Ok(check) : AdventureEndpoints.Problem(result);
    }

    private static async Task<Results<Ok<CondensedRoundResponse>, JsonHttpResult<ApiError>>> CondensedOfRound(
        long id, int round, HttpContext http, PlayService service, CancellationToken ct)
    {
        var result = await service.GetCondensedAsync(AdventureEndpoints.UserId(http), id, round, ct);
        return result.Value is { } condensed ? TypedResults.Ok(condensed) : AdventureEndpoints.Problem(result);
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
