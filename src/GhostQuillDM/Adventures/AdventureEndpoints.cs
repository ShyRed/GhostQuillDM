using GhostQuillDM.Accounts;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Adventures;

public static class AdventureEndpoints
{
    public static void MapAdventureEndpoints(this IEndpointRouteBuilder app)
    {
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapGet("/", List);
        adventures.MapPost("/", Create);
        adventures.MapGet("/providers", Providers);
        // Join requests still need the host's approval, but limit guessing anyway.
        adventures.MapPost("/join", Join).RequireRateLimiting(AccountEndpoints.AuthRateLimit);
        adventures.MapGet("/{id:long}", Get);
        adventures.MapPut("/{id:long}", Update);
        adventures.MapDelete("/{id:long}", Delete);
        adventures.MapPost("/{id:long}/invite-code", RegenerateInviteCode);
        adventures.MapPost("/{id:long}/join-requests/{userId:long}/approve", Approve);
        adventures.MapPost("/{id:long}/join-requests/{userId:long}/reject", Reject);

        var admin = app.MapGroup("/api/admin/adventures").RequireAuthorization(Policies.Admin);
        admin.MapGet("/", AdminList);
        admin.MapDelete("/{id:long}", AdminDelete);
    }

    private static async Task<IResult> List(HttpContext http, AdventureService service, CancellationToken ct) =>
        TypedResults.Ok((await service.ListAsync(UserId(http), ct)).Select(AdventureListItem.From).ToList());

    private static async Task<IResult> Create(CreateAdventureRequest request, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.CreateAsync(UserId(http), request.Title, request.Language, ct);
        return outcome.Value is { } details
            ? TypedResults.Created($"/api/adventures/{details.Adventure.Id}", AdventureResponse.From(details))
            : Problem(outcome);
    }

    /// <summary>The providers a host can pick in the setup form (names only; configuring them is the admin's job).</summary>
    private static async Task<IResult> Providers(ProviderStore providers, CancellationToken ct) =>
        TypedResults.Ok((await providers.ListAsync(ct)).Select(p => new ProviderChoice(p.Id, p.Name)).ToList());

    private static async Task<IResult> Get(long id, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToDetails(await service.GetAsync(UserId(http), id, ct));

    private static async Task<IResult> Update(long id, AdventureSettingsInput input, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToDetails(await service.UpdateSettingsAsync(UserId(http), id, input, ct));

    private static async Task<IResult> Delete(long id, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DeleteAsync(UserId(http), id, ct));

    private static async Task<IResult> RegenerateInviteCode(long id, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.RegenerateInviteCodeAsync(UserId(http), id, ct);
        return outcome.Value is { } code ? TypedResults.Ok(new InviteCodeResponse(code)) : Problem(outcome);
    }

    private static async Task<IResult> Join(JoinByCodeRequest request, HttpContext http, AdventureService service, CancellationToken ct)
    {
        var outcome = await service.JoinAsync(UserId(http), request.Code, ct);
        return outcome.Failure == Failure.None
            ? TypedResults.Ok(new JoinResponse(outcome.Value.AdventureId, outcome.Value.Title, AdventureRole.Pending.ToApi()))
            : Problem(outcome);
    }

    private static async Task<IResult> Approve(long id, long userId, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DecideJoinRequestAsync(UserId(http), id, userId, approve: true, ct));

    private static async Task<IResult> Reject(long id, long userId, HttpContext http, AdventureService service, CancellationToken ct) =>
        ToNoContent(await service.DecideJoinRequestAsync(UserId(http), id, userId, approve: false, ct));

    private static async Task<IResult> AdminList(AdventureService service, CancellationToken ct) =>
        TypedResults.Ok((await service.ListAllAsync(ct))
            .Select(a => new AdminAdventureItem(a.Id, a.Title, a.State.ToDb(), a.HostName, a.PlayerCount, a.CreatedAt))
            .ToList());

    private static async Task<IResult> AdminDelete(long id, AdventureService service, CancellationToken ct) =>
        await service.AdminDeleteAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    private static IResult ToDetails(Outcome<AdventureDetails> outcome) =>
        outcome.Value is { } details ? TypedResults.Ok(AdventureResponse.From(details)) : Problem(outcome);

    private static IResult ToNoContent(Outcome<bool> outcome) =>
        outcome.Failure == Failure.None ? TypedResults.NoContent() : Problem(outcome);

    private static IResult Problem<T>(Outcome<T> outcome)
    {
        var status = outcome.Failure switch
        {
            Failure.NotFound => StatusCodes.Status404NotFound,
            Failure.NotHost => StatusCodes.Status403Forbidden,
            Failure.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
        return TypedResults.Json(new ApiError(outcome.Error ?? ErrorCodes.NotFound), AppJsonContext.Default.ApiError, statusCode: status);
    }

    // The Active policy guarantees a signed-in user with an id claim.
    private static long UserId(HttpContext http) => AccountService.UserId(http.User)!.Value;
}
