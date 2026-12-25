using System.Threading.RateLimiting;
using GhostQuillDM.Accounts;
using GhostQuillDM.Llm;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;

namespace GhostQuillDM.Adventures;

public static class AdventureEndpoints
{
    /// <summary>Rate limit for join requests, per signed-in user (separate from the sign-in limit, which is per IP).</summary>
    public const string JoinRateLimit = "join";

    public static void AddJoinRateLimit(this RateLimiterOptions options, int requestsPerMinute) =>
        options.AddPolicy(JoinRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
            AccountService.UserId(context.User)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = requestsPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapAdventureEndpoints(this IEndpointRouteBuilder app)
    {
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapGet("/", List);
        adventures.MapPost("/", Create);
        adventures.MapGet("/providers", Providers);
        // A join request still needs the host's approval, but limit guessing codes anyway.
        adventures.MapPost("/join", Join).RequireRateLimiting(JoinRateLimit);
        adventures.MapGet("/{id:long}", Get);
        adventures.MapPut("/{id:long}", Update);
        adventures.MapPatch("/{id:long}", Change);
        adventures.MapPut("/{id:long}/provider", (long id, ProviderChangeRequest request, HttpContext http, AdventureService service,
            CancellationToken ct) => SetProvider(service.SetProviderAsync(UserId(http), id, request.ProviderId, ct)));
        adventures.MapDelete("/{id:long}", Delete);
        adventures.MapGet("/{id:long}/usage", Usage);
        adventures.MapPost("/{id:long}/invite-code", RegenerateInviteCode);
        adventures.MapPost("/{id:long}/join-requests/{userId:long}/approve", Approve);
        adventures.MapPost("/{id:long}/join-requests/{userId:long}/reject", Reject);
        adventures.MapPost("/{id:long}/leave", (long id, HttpContext http, AdventureService service, CancellationToken ct) =>
            AsNoContent(service.LeaveAsync(UserId(http), id, ct)));
        adventures.MapPost("/{id:long}/players/{userId:long}/kick", (long id, long userId, KickRequest? request, HttpContext http, AdventureService service,
            CancellationToken ct) => AsNoContent(service.KickAsync(UserId(http), id, userId, request?.Npc == true, request?.Block == true, ct)));
        adventures.MapDelete("/{id:long}/blocks/{userId:long}", (long id, long userId, HttpContext http, AdventureService service, CancellationToken ct) =>
            AsNoContent(service.UnblockAsync(UserId(http), id, userId, ct)));

        var admin = app.MapGroup("/api/admin/adventures").RequireAuthorization(Policies.Admin);
        admin.MapGet("/", AdminList);
        admin.MapDelete("/{id:long}", AdminDelete);
    }

    private static async Task<Ok<List<AdventureListItem>>> List(HttpContext http, AdventureService service, CancellationToken ct) =>
        TypedResults.Ok((await service.ListAsync(UserId(http), ct)).Select(AdventureListItem.From).ToList());

    private static async Task<Results<Created<AdventureResponse>, JsonHttpResult<ApiError>>> Create(
        CreateAdventureRequest request, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.CreateAsync(UserId(http), request.Title, request.Language, ct);
        return outcome.Value is { } details
            ? TypedResults.Created($"/api/adventures/{details.Adventure.Id}", AdventureResponse.From(details))
            : Problem(outcome);
    }

    /// <summary>The providers a host can pick in the setup (names only; configuring them is the admin's job).</summary>
    private static async Task<Ok<List<ProviderChoice>>> Providers(ProviderStore providers, CancellationToken ct) =>
        TypedResults.Ok((await providers.ListAsync(ct)).Select(p => new ProviderChoice(p.Id, p.Name)).ToList());

    private static async Task<Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>>> SetProvider(Task<Outcome<AdventureDetails>> outcome) =>
        ToDetails(await outcome);

    private static async Task<Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>>> Get(
        long id, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToDetails(await service.GetAsync(UserId(http), id, ct));

    private static async Task<Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>>> Update(
        long id, AdventureSettingsInput input, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToDetails(await service.UpdateSettingsAsync(UserId(http), id, input, ct));

    private static async Task<Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>>> Change(
        long id, AdventureSettingsChanges changes, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToDetails(await service.ChangeSettingsAsync(UserId(http), id, changes, ct));

    /// <summary>The host's view of the adventure's token totals (#29).</summary>
    private static async Task<Results<Ok<UsageTotals>, JsonHttpResult<ApiError>>> Usage(
        long id, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.GetUsageAsync(UserId(http), id, ct);
        return outcome.Value is { } usage ? TypedResults.Ok(usage) : Problem(outcome);
    }

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> Delete(
        long id, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DeleteAsync(UserId(http), id, ct));

    private static async Task<Results<Ok<InviteCodeResponse>, JsonHttpResult<ApiError>>> RegenerateInviteCode(
        long id, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.RegenerateInviteCodeAsync(UserId(http), id, ct);
        return outcome.Value is { } code ? TypedResults.Ok(new InviteCodeResponse(code)) : Problem(outcome);
    }

    private static async Task<Results<Ok<JoinResponse>, JsonHttpResult<ApiError>>> Join(
        JoinByCodeRequest request, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.JoinAsync(UserId(http), request.Code, ct);
        if (outcome.Error == AdventureErrors.AlreadyJoined)
        {
            return TypedResults.Json(new ApiError(outcome.Error, AdventureId: outcome.Value.AdventureId), AppJsonContext.Default.ApiError,
                statusCode: StatusCodes.Status409Conflict);
        }
        return outcome.Failure == Failure.None
            ? TypedResults.Ok(new JoinResponse(outcome.Value.AdventureId, outcome.Value.Title, AdventureRole.Requested.ToApi()))
            : Problem(outcome);
    }

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> Approve(
        long id, long userId, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DecideJoinRequestAsync(UserId(http), id, userId, approve: true, ct));

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> Reject(
        long id, long userId, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DecideJoinRequestAsync(UserId(http), id, userId, approve: false, ct));

    /// <summary>Every adventure, most recently active first, with its token totals (#29), last activity and given-up turn final jobs (#30).</summary>
    private static async Task<Ok<List<AdminAdventureItem>>> AdminList(AdventureService service, CallLogStore callLog, CancellationToken ct)
    {
        var usage = await callLog.AllAdventureUsageAsync(ct);
        return TypedResults.Ok((await service.ListAllAsync(ct))
            .Select(a => new AdminAdventureItem(a.Id, a.Title, a.State.ToDb(), a.HostName, a.PlayerCount, a.CreatedAt, a.LastActivityAt,
                a.FailedJobs, usage.GetValueOrDefault(a.Id, UsageTotals.None)))
            .ToList());
    }

    private static async Task<Results<NoContent, NotFound<ApiError>>> AdminDelete(long id, AdventureService service, CancellationToken ct) =>
        await service.AdminDeleteAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    private static Results<Ok<AdventureResponse>, JsonHttpResult<ApiError>> ToDetails(Outcome<AdventureDetails> outcome) =>
        outcome.Value is { } details ? TypedResults.Ok(AdventureResponse.From(details)) : Problem(outcome);

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> AsNoContent(Task<Outcome<bool>> outcome) => ToNoContent(await outcome);

    private static Results<NoContent, JsonHttpResult<ApiError>> ToNoContent(Outcome<bool> outcome) =>
        outcome.Failure == Failure.None ? TypedResults.NoContent() : Problem(outcome);

    internal static JsonHttpResult<ApiError> Problem<T>(Outcome<T> outcome)
    {
        var status = outcome.Failure switch
        {
            Failure.NotFound => StatusCodes.Status404NotFound,
            Failure.NotHost or Failure.Forbidden => StatusCodes.Status403Forbidden,
            Failure.Conflict => StatusCodes.Status409Conflict,
            Failure.TooMany => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status400BadRequest,
        };
        return TypedResults.Json(new ApiError(outcome.Error ?? ErrorCodes.NotFound, outcome.Limit, outcome.Fields), AppJsonContext.Default.ApiError, statusCode: status);
    }

    // The Active policy guarantees a signed-in user with an id claim.
    internal static long UserId(HttpContext http) => AccountService.UserId(http.User)!.Value;
}
