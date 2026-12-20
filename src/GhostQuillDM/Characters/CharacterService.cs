using GhostQuillDM.Adventures;

namespace GhostQuillDM.Characters;

/// <summary>
/// The character builder and character sheets (docs/spec.md §4). Free of HTTP: every method takes the acting user's id.
/// Only the adventure's host and players see its characters; everyone else gets NotFound, as for the adventure itself.
/// Every change runs as a command of the adventure (<see cref="AdventureCommandQueue"/>, ADR-0010) and checks access inside it.
/// </summary>
public sealed class CharacterService(AdventureStore adventures, CharacterStore store, AdventureCommandQueue queue, TimeProvider clock)
{
    /// <summary>A player (or the host, who thereby becomes a player) builds their one character for the adventure.</summary>
    public Task<Outcome<Character>> CreateAsync(long userId, long adventureId, CreateCharacterRequest input, CancellationToken ct = default) =>
        queue.RunAsync(adventureId, () => CreateCommandAsync(userId, adventureId, input), ct);

    private async Task<Outcome<Character>> CreateCommandAsync(long userId, long adventureId, CreateCharacterRequest input)
    {
        var ct = CancellationToken.None;
        if (!await CanSeeAdventureAsync(userId, adventureId, ct))
        {
            return Outcome<Character>.NotFound();
        }
        var (error, details) = CharacterRules.CheckDetails(input.Name, input.Concept, input.Appearance, input.Background);
        if (error is not null)
        {
            return Outcome<Character>.Fail(Failure.Invalid, error);
        }
        var (result, id) = await store.CreateAsync(adventureId, userId, details!, input.Attributes, clock.GetUtcNow(), ct);
        return result switch
        {
            CharacterStore.CreateResult.Created => await GetAsync(userId, adventureId, id, ct),
            CharacterStore.CreateResult.Finished => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.AdventureFinished),
            CharacterStore.CreateResult.CharacterExists => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.CharacterExists),
            CharacterStore.CreateResult.InvalidAttributes => Outcome<Character>.Fail(Failure.Invalid, CharacterErrors.InvalidAttributeValues),
            CharacterStore.CreateResult.Full => Outcome<Character>.Fail(Failure.Conflict, AdventureErrors.AdventureFull),
            CharacterStore.CreateResult.NameTaken => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.NameTaken),
            _ => Outcome<Character>.NotFound(),
        };
    }

    public async Task<Outcome<List<Character>>> ListAsync(long userId, long adventureId, CancellationToken ct = default) =>
        await CanSeeAdventureAsync(userId, adventureId, ct)
            ? Outcome<List<Character>>.Ok(await store.ListAsync(adventureId, ct))
            : Outcome<List<Character>>.NotFound();

    public async Task<Outcome<Character>> GetAsync(long userId, long adventureId, long characterId, CancellationToken ct = default) =>
        await CanSeeAdventureAsync(userId, adventureId, ct) && await store.GetAsync(adventureId, characterId, ct) is { } character
            ? Outcome<Character>.Ok(character)
            : Outcome<Character>.NotFound();

    /// <summary>The character's player edits their fields of the sheet; nothing else on it changes.</summary>
    public Task<Outcome<Character>> UpdateAsync(long userId, long adventureId, long characterId, UpdateCharacterRequest input,
        CancellationToken ct = default) =>
        queue.RunAsync(adventureId, () => UpdateCommandAsync(userId, adventureId, characterId, input), ct);

    private async Task<Outcome<Character>> UpdateCommandAsync(long userId, long adventureId, long characterId, UpdateCharacterRequest input)
    {
        var ct = CancellationToken.None;
        var current = await GetAsync(userId, adventureId, characterId, ct);
        if (current.Value is not { } character)
        {
            return current;
        }
        if (character.UserId != userId)
        {
            return Outcome<Character>.Fail(Failure.Forbidden, CharacterErrors.NotYourCharacter);
        }
        var (error, details) = CharacterRules.CheckDetails(input.Name, input.Concept, input.Appearance, input.Background);
        if (error is not null)
        {
            return Outcome<Character>.Fail(Failure.Invalid, error);
        }
        return await store.UpdateDetailsAsync(adventureId, characterId, userId, details!, clock.GetUtcNow(), ct) switch
        {
            CharacterStore.UpdateResult.Done => await GetAsync(userId, adventureId, characterId, ct),
            CharacterStore.UpdateResult.NotYours => Outcome<Character>.Fail(Failure.Forbidden, CharacterErrors.NotYourCharacter),
            CharacterStore.UpdateResult.Finished => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.AdventureFinished),
            CharacterStore.UpdateResult.NameTaken => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.NameTaken),
            CharacterStore.UpdateResult.DmTurnRunning => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.DmTurnRunning),
            _ => Outcome<Character>.NotFound(),
        };
    }

    /// <summary>The character's player re-sets its attribute values while the adventure is in Setup, e.g. after the host changed the list.</summary>
    public Task<Outcome<Character>> ReplaceAttributesAsync(long userId, long adventureId, long characterId, ReplaceAttributesRequest input,
        CancellationToken ct = default) =>
        queue.RunAsync(adventureId, () => ReplaceAttributesCommandAsync(userId, adventureId, characterId, input), ct);

    private async Task<Outcome<Character>> ReplaceAttributesCommandAsync(long userId, long adventureId, long characterId,
        ReplaceAttributesRequest input)
    {
        // A started command runs to the end (ADR-0010).
        var ct = CancellationToken.None;
        if (!await CanSeeAdventureAsync(userId, adventureId, ct))
        {
            return Outcome<Character>.NotFound();
        }
        return await store.ReplaceAttributesAsync(adventureId, characterId, userId, input.Attributes, clock.GetUtcNow(), ct) switch
        {
            CharacterStore.ReplaceResult.Done => await GetAsync(userId, adventureId, characterId, ct),
            CharacterStore.ReplaceResult.NotYours => Outcome<Character>.Fail(Failure.Forbidden, CharacterErrors.NotYourCharacter),
            CharacterStore.ReplaceResult.NotInSetup => Outcome<Character>.Fail(Failure.Conflict, CharacterErrors.AttributesFixed),
            CharacterStore.ReplaceResult.InvalidAttributes => Outcome<Character>.Fail(Failure.Invalid, CharacterErrors.InvalidAttributeValues),
            _ => Outcome<Character>.NotFound(),
        };
    }

    /// <summary>
    /// Whether every character with a player has attribute values that fit the adventure's current list and range. Starting
    /// the adventure (#8) is refused while any such character still needs updating; inside the start transaction, use
    /// <see cref="CharacterStore.AllCharactersValidAsync(Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction?, long, CancellationToken)"/>.
    /// No access check: for the server's own use.
    /// </summary>
    public Task<bool> AllCharactersValidAsync(long adventureId, CancellationToken ct = default) => store.AllCharactersValidAsync(adventureId, ct);

    /// <summary>The host (with or without a character) and the players; not users with a join request, not admins.</summary>
    private async Task<bool> CanSeeAdventureAsync(long userId, long adventureId, CancellationToken ct) =>
        await adventures.RoleAsync(adventureId, userId, ct) is AdventureRole.Host or AdventureRole.Player;
}
