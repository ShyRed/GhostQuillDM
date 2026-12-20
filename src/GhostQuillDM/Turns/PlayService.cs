using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// The round loop after the opening (docs/spec.md §5, ADR-0015): the player phase, in which every character with a player submits
/// and edits one action, and the start of the DM turn that resolves the round, once everyone has acted or the host forces it.
/// Free of HTTP; every change runs as a command of the adventure (ADR-0010) and checks the user's role inside it. No LLM call runs
/// inside a command: the turn is written by <see cref="TurnRunner"/> in the background.
/// Until the DM turn starts, an action's text reaches only its author; everyone else learns only that the character has acted.
/// </summary>
public sealed class PlayService(
    AdventureStore adventures,
    RoundStore rounds,
    TurnStore turns,
    CharacterStore characters,
    ProviderStore providers,
    SettingsStore settings,
    TurnRunner runner,
    FeedHub hub,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options)
{
    /// <summary>The adventure's newest round as the user sees it; the host and the players only (NotFound for everyone else).</summary>
    public async Task<Outcome<RoundResponse>> GetRoundAsync(long userId, long id, CancellationToken ct = default)
    {
        if (await adventures.RoleAsync(id, userId, ct) is not (AdventureRole.Host or AdventureRole.Player))
        {
            return Outcome<RoundResponse>.NotFound();
        }
        return Outcome<RoundResponse>.Ok(await rounds.ViewAsync(id, userId, await settings.GetActionMaxLengthAsync(ct), ct));
    }

    /// <summary>
    /// Submits the user's action for round <see cref="ActionRequest.Round"/>, or replaces it, while that round's player phase lasts.
    /// When every character with a player has acted, the DM turn starts. Refused with an error code when the text is empty
    /// (<c>invalid_action</c>), longer than the safety cap (<c>action_too_long</c>) or holds control characters; when the adventure is
    /// not Active (<c>not_active</c>, <c>adventure_finished</c>); when the user has no character (<c>no_character</c>); and when the
    /// round's DM turn has started (<c>dm_turn_started</c>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> SubmitAsync(long userId, long id, ActionRequest request, CancellationToken ct = default)
    {
        if (request.Round is not (> 0 and var round))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        var text = OocText.Clean(request.Text);
        if (!OocText.HasVisibleText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidAction);
        }
        if (text.Length > await settings.GetActionMaxLengthAsync(ct))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.ActionTooLong);
        }
        if (!AdventureRules.IsCleanText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, AdventureErrors.InvalidCharacters);
        }
        return await queue.RunAsync(id, async () =>
        {
            if (await adventures.RoleAsync(id, userId) is not (AdventureRole.Host or AdventureRole.Player))
            {
                return Outcome<RoundResponse>.NotFound();
            }
            var (result, events, start) = await rounds.SubmitAsync(id, userId, round, text, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done)
            {
                return Refused(result);
            }
            foreach (var appended in events)
            {
                hub.Publish(id, appended);
            }
            if (start is not null)
            {
                await BeginTurnAsync(id, start);
            }
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// The host starts the round's DM turn now, before every character has acted (those without an action are holding back), or
    /// again after its last attempt failed. Refused for players (<c>not_host</c>), unless the adventure is Active, and while the turn
    /// is being written (<c>dm_turn_started</c>).
    /// </summary>
    public Task<Outcome<RoundResponse>> ForceTurnAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            switch (await adventures.RoleAsync(id, userId))
            {
                case AdventureRole.Host:
                    break;
                case AdventureRole.Player:
                    return Outcome<RoundResponse>.NotHost();
                default:
                    return Outcome<RoundResponse>.NotFound();
            }
            var (result, appended, start) = await rounds.ForceTurnAsync(id, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done || appended is null || start is null)
            {
                return Refused(result);
            }
            hub.Publish(id, appended);
            await BeginTurnAsync(id, start);
            return await GetRoundAsync(userId, id);
        }, ct);

    /// <summary>
    /// Part of the command that started the turn: reads what the turn is written from (the settings, the campaign bible as it is now,
    /// the player characters and the recent rounds), then hands the attempt to the runner.
    /// </summary>
    private async Task BeginTurnAsync(long id, TurnStart start)
    {
        var adventure = (await adventures.GetAsync(id))!;
        var providerId = adventure.Settings.ProviderId ?? 0;
        var contextSize = (await providers.GetAsync(providerId))?.ContextSize ?? 8192;
        var maxTokens = options.Value.DmMaxTokens;
        // More than can fit by any estimate: the prompt trims further.
        var historyChars = Math.Max(0, contextSize - maxTokens) * 4;
        var input = new TurnInput(
            OpeningInput.From(adventure, await characters.ListAsync(id)),
            (await turns.GetBibleAsync(id))?.Text ?? string.Empty,
            start.Job.Round,
            await rounds.HistoryAsync(id, start.Job.Round, historyChars),
            start.Actions,
            contextSize,
            maxTokens);
        runner.Begin(start.Job, providerId, input);
    }

    private static Outcome<RoundResponse> Refused(RoundStore.PlayResult result) => result switch
    {
        RoundStore.PlayResult.Finished => Outcome<RoundResponse>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
        RoundStore.PlayResult.NotActive => Outcome<RoundResponse>.Fail(Failure.Conflict, TurnErrors.NotActive),
        RoundStore.PlayResult.NoCharacter => Outcome<RoundResponse>.Fail(Failure.Forbidden, PlayErrors.NoCharacter),
        RoundStore.PlayResult.DmTurnStarted => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnStarted),
        RoundStore.PlayResult.InvalidRound => Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound),
        _ => Outcome<RoundResponse>.NotFound(),
    };
}
