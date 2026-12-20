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
    /// <summary>
    /// The adventure's newest round as the user sees it; the host and the players only (NotFound for everyone else). During the player
    /// phase it says about how much of an action the DM reads (<see cref="RoundResponse.ActionReadLimit"/>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> GetRoundAsync(long userId, long id, CancellationToken ct = default)
    {
        if (await adventures.RoleAsync(id, userId, ct) is not (AdventureRole.Host or AdventureRole.Player))
        {
            return Outcome<RoundResponse>.NotFound();
        }
        var view = await rounds.ViewAsync(id, userId, await settings.GetActionMaxLengthAsync(ct), ct);
        if (view.Phase != Phases.Players || view.Round is not { } round || await adventures.GetAsync(id, ct) is not { } adventure)
        {
            return Outcome<RoundResponse>.Ok(view);
        }
        // Players may read this, so it is worked out without the secret campaign bible.
        var input = OpeningInput.From(adventure, await characters.ListAsync(id, ct));
        var acting = input.Characters.Select(c => new RevealedAction(null, c.Name, false, "")).ToList();
        var contextSize = await ContextSizeAsync(adventure.Settings.ProviderId, ct);
        var limit = DmPrompts.ActionReadLimit(input, round, acting, contextSize, DmPrompts.ReplyReserve(contextSize, options.Value.DmMaxTokens));
        return Outcome<RoundResponse>.Ok(view with { ActionReadLimit = limit > 0 ? limit : null });
    }

    /// <summary>The length of an action as the safety cap counts it: Unicode code points, so an emoji counts once.</summary>
    public static int Length(string text) => text.EnumerateRunes().Count();

    /// <summary>
    /// Submits the user's action for round <see cref="ActionRequest.Round"/>, or replaces it, while that round's player phase lasts.
    /// When every character with a player has acted, the DM turn starts. Refused with an error code when the text is empty
    /// (<c>invalid_action</c>), longer than the safety cap (<c>action_too_long</c>) or holds control characters; when the adventure is
    /// not Active (<c>not_active</c>, <c>adventure_finished</c>); when the user has no character (<c>no_character</c>); and when the
    /// round's DM turn has started (<c>dm_turn_started</c>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> SubmitAsync(long userId, long id, ActionRequest request, CancellationToken ct = default)
    {
        if (request.Round is not (> 0 and <= int.MaxValue and var number))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        var round = (int)number;
        var text = OocText.Clean(request.Text);
        if (!OocText.HasVisibleText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidAction);
        }
        if (Length(text) > await settings.GetActionMaxLengthAsync(ct))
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
    /// The host starts the DM turn of round <paramref name="round"/> now, before every character has acted (those without an action
    /// are holding back), or again after its last attempt failed. Refused for players (<c>not_host</c>), unless the adventure is
    /// Active, while the turn is being written and for an earlier round (<c>dm_turn_started</c>), and for a round that has not begun
    /// (<c>invalid_round</c>), so a stale page cannot start a round nobody could act in yet.
    /// </summary>
    public async Task<Outcome<RoundResponse>> ForceTurnAsync(long userId, long id, long? round, CancellationToken ct = default)
    {
        if (round is not (> 0 and <= int.MaxValue and var number))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        return await queue.RunAsync(id, async () =>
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
            var (result, appended, start) = await rounds.ForceTurnAsync(id, (int)number, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done || appended is null || start is null)
            {
                return Refused(result);
            }
            hub.Publish(id, appended);
            await BeginTurnAsync(id, start);
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// Part of the command that started the turn, after its commit: reads what the turn is written from (the settings, the campaign
    /// bible as it is now, the player characters and the recent rounds), then hands the attempt to the runner. If anything fails
    /// here, the attempt is recorded as failed (<c>server_error</c>) like a failed LLM call before the error goes on to the caller,
    /// so the round never waits for work that was never started, and the host can start it again.
    /// </summary>
    private async Task BeginTurnAsync(long id, TurnStart start)
    {
        var handedOver = false;
        try
        {
            await HandOverAsync(id, start);
            handedOver = true;
        }
        finally
        {
            if (!handedOver && await turns.FailTurnAsync(start.Job, TurnErrors.ServerError, clock.GetUtcNow()) is { } failed)
            {
                hub.Publish(id, failed);
            }
        }
    }

    private async Task HandOverAsync(long id, TurnStart start)
    {
        var adventure = await adventures.GetAsync(id) ?? throw new InvalidOperationException("The adventure is gone.");
        var providerId = adventure.Settings.ProviderId ?? 0;
        var contextSize = await ContextSizeAsync(providerId);
        var maxTokens = DmPrompts.ReplyReserve(contextSize, options.Value.DmMaxTokens);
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

    /// <summary>The context size of the adventure's provider; the default of a new provider if it has none (the call then fails).</summary>
    private async Task<int> ContextSizeAsync(long? providerId, CancellationToken ct = default) =>
        providerId is { } provider && await providers.GetAsync(provider, ct) is { } found ? found.ContextSize : 8192;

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
