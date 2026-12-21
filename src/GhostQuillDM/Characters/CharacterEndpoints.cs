using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Characters;

public static class CharacterEndpoints
{
    public static void MapCharacterEndpoints(this IEndpointRouteBuilder app)
    {
        var characters = app.MapGroup("/api/adventures/{adventureId:long}/characters").RequireAuthorization(Policies.Active);
        characters.MapGet("/", List);
        characters.MapPost("/", Create);
        characters.MapGet("/{id:long}", Get);
        characters.MapPut("/{id:long}", Update);
        characters.MapPut("/{id:long}/attributes", ReplaceAttributes);
        characters.MapPut("/{id:long}/status", (long adventureId, long id, CharacterStatusRequest request, HttpContext http, CharacterService service,
            CancellationToken ct) => Sheet(service.SetStatusAsync(AdventureEndpoints.UserId(http), adventureId, id, request.Status, ct)));
        characters.MapPost("/{id:long}/die", (long adventureId, long id, LetDieRequest? request, HttpContext http, CharacterService service,
            CancellationToken ct) => Sheet(service.LetDieAsync(AdventureEndpoints.UserId(http), adventureId, id, request?.Confirm == true, ct)));
    }

    private static async Task<Results<Ok<List<CharacterSheetResponse>>, JsonHttpResult<ApiError>>> List(
        long adventureId, HttpContext http, CharacterService service, CancellationToken ct)
    {
        var outcome = await service.ListAsync(AdventureEndpoints.UserId(http), adventureId, ct);
        return outcome.Value is { } list
            ? TypedResults.Ok(list.Select(CharacterSheetResponse.From).ToList())
            : AdventureEndpoints.Problem(outcome);
    }

    private static async Task<Results<Created<CharacterSheetResponse>, JsonHttpResult<ApiError>>> Create(
        long adventureId, CreateCharacterRequest request, HttpContext http, CharacterService service, CancellationToken ct)
    {
        var outcome = await service.CreateAsync(AdventureEndpoints.UserId(http), adventureId, request, ct);
        return outcome.Value is { } character
            ? TypedResults.Created($"/api/adventures/{adventureId}/characters/{character.Id}", CharacterSheetResponse.From(character))
            : AdventureEndpoints.Problem(outcome);
    }

    private static async Task<Results<Ok<CharacterSheetResponse>, JsonHttpResult<ApiError>>> Get(
        long adventureId, long id, HttpContext http, CharacterService service, CancellationToken ct) =>
        ToSheet(await service.GetAsync(AdventureEndpoints.UserId(http), adventureId, id, ct));

    private static async Task<Results<Ok<CharacterSheetResponse>, JsonHttpResult<ApiError>>> Update(
        long adventureId, long id, UpdateCharacterRequest request, HttpContext http, CharacterService service, CancellationToken ct) =>
        ToSheet(await service.UpdateAsync(AdventureEndpoints.UserId(http), adventureId, id, request, ct));

    private static async Task<Results<Ok<CharacterSheetResponse>, JsonHttpResult<ApiError>>> ReplaceAttributes(
        long adventureId, long id, ReplaceAttributesRequest request, HttpContext http, CharacterService service, CancellationToken ct) =>
        ToSheet(await service.ReplaceAttributesAsync(AdventureEndpoints.UserId(http), adventureId, id, request, ct));

    private static async Task<Results<Ok<CharacterSheetResponse>, JsonHttpResult<ApiError>>> Sheet(Task<Outcome<Character>> outcome) =>
        ToSheet(await outcome);

    private static Results<Ok<CharacterSheetResponse>, JsonHttpResult<ApiError>> ToSheet(Outcome<Character> outcome) =>
        outcome.Value is { } character ? TypedResults.Ok(CharacterSheetResponse.From(character)) : AdventureEndpoints.Problem(outcome);
}
