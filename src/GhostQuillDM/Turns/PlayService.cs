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
    ActionCondenser condenser,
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
        var limit = await ReadLimitAsync(adventure, round, ct);
        return Outcome<RoundResponse>.Ok(view with { ActionReadLimit = limit > 0 ? limit : null });
    }

    /// <summary>
    /// About how many characters of an action the DM reads at least in round <paramref name="round"/>
    /// (<see cref="DmPrompts.ActionReadLimit"/>): what <see cref="RoundResponse.ActionReadLimit"/> reports, and the limit beyond
    /// which an action is condensed. Players may read it, so it is worked out without the secret campaign bible. 0 when the context
    /// is too small for a usable prompt.
    /// </summary>
    private async Task<int> ReadLimitAsync(Adventure adventure, int round, CancellationToken ct = default)
    {
        var input = OpeningInput.From(adventure, await characters.ListAsync(adventure.Id, ct));
        var acting = input.Characters.Select(c => new RevealedAction(null, c.Name, false, "")).ToList();
        var contextSize = await ContextSizeAsync(adventure.Settings.ProviderId, ct);
        return DmPrompts.ActionReadLimit(input, round, acting, contextSize, DmPrompts.ReplyReserve(contextSize, options.Value.DmMaxTokens));
    }

    /// <summary>
    /// At startup, before the server takes requests: condense jobs that a server stop cut short are recorded as failed, except those of
    /// actions still in an open player phase, which start once more (ADR-0016). An action that no longer needs condensing (the read
    /// limit grew meanwhile) is recorded as failed too, as interrupted. Returns how many failed and how many started again.
    /// </summary>
    public async Task<(int Failed, int Resumed)> RecoverCondensingAsync(CancellationToken ct = default)
    {
        var (failed, resume) = await rounds.RecoverCondensingAsync(ct);
        var resumed = 0;
        foreach (var job in resume)
        {
            var adventure = await adventures.GetAsync(job.AdventureId, ct);
            var limit = adventure is null ? 0 : await ReadLimitAsync(adventure, job.Round, ct);
            if (adventure is null || limit <= 0 || Length(job.Text) <= limit)
            {
                await rounds.RecordCondensedAsync(job.ActionId, job.Version, null, TurnErrors.Interrupted, ct);
                failed++;
                continue;
            }
            condenser.Begin(new CondenseJob(job.AdventureId, job.ActionId, job.Version, adventure.Settings.ProviderId ?? 0, adventure.Language,
                job.CharacterName, job.Text, limit));
            resumed++;
        }
        return (failed, resumed);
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
            if (await adventures.RoleAsync(id, userId) is not (AdventureRole.Host or AdventureRole.Player)
                || await adventures.GetAsync(id) is not { } adventure)
            {
                return Outcome<RoundResponse>.NotFound();
            }
            var limit = await ReadLimitAsync(adventure, round);
            var (result, events, start, condense) = await rounds.SubmitAsync(id, userId, round, text, limit, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done)
            {
                return Refused(result);
            }
            foreach (var appended in events)
            {
                hub.Publish(id, appended);
            }
            // Before the turn begins: a turn that starts now waits for this job.
            if (condense is { Start: true })
            {
                var name = (await characters.ListAsync(id)).Find(c => c.UserId == userId)?.Details.Name ?? "";
                condenser.Begin(new CondenseJob(id, condense.ActionId, condense.Version, adventure.Settings.ProviderId ?? 0, adventure.Language,
                    name, text, limit));
            }
            else if (condense is not null)
            {
                condenser.Cancel(condense.ActionId);
            }
            if (start is not null)
            {
                await BeginTurnAsync(id, start);
            }
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// The author writes the condensed version of their action for round <see cref="CondensedRequest.Round"/> themselves, while that
    /// round's player phase lasts (ADR-0016). It becomes author-written: the DM reads it, and it is not condensed again unless the full
    /// text is edited. A condense job still running for the action stops. Refused like a submit, and with <c>action_not_condensed</c>
    /// when the action is short enough to be read whole, and <c>condensed_too_long</c>, carrying the limit, when the text is longer
    /// than the DM reads of an action.
    /// </summary>
    public async Task<Outcome<RoundResponse>> CondenseAsync(long userId, long id, CondensedRequest request, CancellationToken ct = default)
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
        if (!AdventureRules.IsCleanText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, AdventureErrors.InvalidCharacters);
        }
        return await queue.RunAsync(id, async () =>
        {
            if (await adventures.RoleAsync(id, userId) is not (AdventureRole.Host or AdventureRole.Player)
                || await adventures.GetAsync(id) is not { } adventure)
            {
                return Outcome<RoundResponse>.NotFound();
            }
            var limit = await ReadLimitAsync(adventure, round);
            var (result, actionId) = await rounds.SetCondensedAsync(id, userId, round, text, limit);
            switch (result)
            {
                case RoundStore.PlayResult.Done when actionId is { } action:
                    condenser.Cancel(action);
                    return await GetRoundAsync(userId, id);
                case RoundStore.PlayResult.CondensedTooLong:
                    return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.CondensedTooLong, limit);
                default:
                    return Refused(result);
            }
        }, ct);
    }

    /// <summary>
    /// The condensed versions of round <paramref name="round"/>'s actions: what the DM read in place of the long ones. Everyone in the
    /// adventure may open them once the round's DM turn has started (<c>dm_turn_not_started</c> before; NotFound for everyone else).
    /// </summary>
    public async Task<Outcome<CondensedRoundResponse>> GetCondensedAsync(long userId, long id, int round, CancellationToken ct = default)
    {
        if (await adventures.RoleAsync(id, userId, ct) is not (AdventureRole.Host or AdventureRole.Player))
        {
            return Outcome<CondensedRoundResponse>.NotFound();
        }
        return await rounds.CondensedOfRoundAsync(id, round, ct) is { } condensed
            ? Outcome<CondensedRoundResponse>.Ok(condensed)
            : Outcome<CondensedRoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnNotStarted);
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
        RoundStore.PlayResult.NotCondensed => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.ActionNotCondensed),
        _ => Outcome<RoundResponse>.NotFound(),
    };
}
