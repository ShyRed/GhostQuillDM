using GhostQuillDM.Accounts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Turns;

public static class TurnFinalJobErrors
{
    /// <summary>An admin retried or skipped a turn final job that is not given up (any more): it waits, runs, is done or was skipped.</summary>
    public const string JobNotFailed = "job_not_failed";

    /// <summary>An admin retried a given-up job whose hook is no longer registered: nothing would run it, so it can only be skipped.</summary>
    public const string HookNotRegistered = "hook_not_registered";
}

/// <summary>
/// The turn final jobs that were given up (#30, ADR-0017), for admins only, like every <c>/api/admin</c> route: the list server-wide, and
/// retrying or skipping one. A given-up job holds back its hook's later rounds of the adventure until then.
/// </summary>
public static class TurnFinalJobEndpoints
{
    public static void MapTurnFinalJobEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/turn-final-jobs").RequireAuthorization(Policies.Admin);
        admin.MapGet("/", List);
        admin.MapPost("/{id:long}/retry", (long id, TurnFinality finality, CancellationToken ct) => ToResult(finality.RetryAsync(id, ct)));
        admin.MapPost("/{id:long}/skip", (long id, TurnFinality finality, CancellationToken ct) => ToResult(finality.SkipAsync(id, ct)));
    }

    private static async Task<Ok<List<GivenUpJob>>> List(TurnFinality finality, CancellationToken ct) =>
        TypedResults.Ok(await finality.GivenUpAsync(ct));

    private static async Task<Results<NoContent, NotFound<ApiError>, Conflict<ApiError>>> ToResult(Task<TurnFinality.AdminChange> change) =>
        await change switch
        {
            TurnFinality.AdminChange.Done => TypedResults.NoContent(),
            TurnFinality.AdminChange.NotFound => TypedResults.NotFound(new ApiError(ErrorCodes.NotFound)),
            TurnFinality.AdminChange.HookNotRegistered => TypedResults.Conflict(new ApiError(TurnFinalJobErrors.HookNotRegistered)),
            _ => TypedResults.Conflict(new ApiError(TurnFinalJobErrors.JobNotFailed)),
        };
}
