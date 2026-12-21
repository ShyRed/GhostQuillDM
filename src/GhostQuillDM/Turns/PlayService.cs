using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// The round loop after the opening (docs/spec.md §5, ADR-0015): the player phase, in which every character with a player submits
/// and edits one action, and the start of the DM turn that resolves the round, once everyone has acted or the host forces it; and the
/// edit window between them (ADR-0017), in which the host may regenerate or edit the latest DM turn until the next round's first action
/// makes it final (<see cref="TurnFinality"/>).
/// Free of HTTP; every change runs as a command of the adventure (ADR-0010) and checks the user's role inside it. No LLM call runs
/// inside a command: the turn is written by <see cref="TurnRunner"/> in the background.
/// Until the DM turn starts, an action's text reaches only its author; everyone else learns only that the character has acted.
/// </summary>
/// <summary>Starts the newest round's DM turn from outside the player commands. Call it from inside a command of the adventure.</summary>
public interface IRoundStarter
{
    /// <summary>Starts it when every character that can act has acted (#13): after a "turn final" job made a character Down or dead.</summary>
    Task StartIfEveryoneActedAsync(long adventureId);

    /// <summary>
    /// Starts round <paramref name="roundId"/>'s DM turn because its turn deadline has passed (#12), as if the host forced it; nothing if
    /// that round is no longer in its player phase.
    /// </summary>
    Task StartAtDeadlineAsync(long adventureId, long roundId);
}

public sealed class PlayService(
    AdventureStore adventures,
    RoundStore rounds,
    TurnStore turns,
    CharacterStore characters,
    ProviderStore providers,
    TokenCalibrationStore calibration,
    SettingsStore settings,
    ChapterStore chapters,
    TurnRunner runner,
    ActionCondenser condenser,
    TurnFinality finality,
    TurnDeadlineStore deadlineStore,
    TurnDeadlines deadlines,
    FeedHub hub,
    AdventureCommandQueue queue,
    IDice dice,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options) : IRoundStarter
{
    /// <summary>The longest text the host may give a DM turn, in code points: several times the longest reply at the default token cap.</summary>
    public const int DmTurnMax = 20_000;

    /// <summary>
    /// The adventure's newest round as the user sees it; the host and the players only (NotFound for everyone else). During the player
    /// phase it says about how much of an action the DM reads (<see cref="RoundResponse.ActionReadLimit"/>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> GetRoundAsync(long userId, long id, CancellationToken ct = default)
    {
        var role = await adventures.RoleAsync(id, userId, ct);
        if (role is not (AdventureRole.Host or AdventureRole.Player))
        {
            return Outcome<RoundResponse>.NotFound();
        }
        var view = await rounds.ViewAsync(id, userId, await settings.GetActionMaxLengthAsync(ct), role == AdventureRole.Host, ct);
        if (view.Phase is Phases.Players or Phases.Regenerating && await deadlineStore.CurrentAsync(id, clock.GetUtcNow(), ct) is { } deadline)
        {
            view = view with { Deadline = deadline.View };
        }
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
    /// which an action is condensed. Players may read it, so it is worked out without the secret campaign bible and memory, but with the round's
    /// check requests and cast changes, which the turn's prompt holds too, and whether the adventure has a synopsis (#21, below). 0 when the
    /// context is too small for a usable prompt.
    /// </summary>
    private async Task<int> ReadLimitAsync(Adventure adventure, int round, CancellationToken ct = default)
    {
        var cast = await characters.ListAsync(adventure.Id, ct);
        var input = OpeningInput.From(adventure, cast);
        var acting = input.Characters.Select(c => new RevealedAction(null, c.Name, false, "")).ToList();
        var (contextSize, perToken) = await NarrationAsync(adventure.Settings.ProviderId, adventure.Language, ct);
        // Whether the adventure has a synopsis (#21): the turn's prompt reserves the synopsis cap only then, and a limit worked out without it would
        // promise more of each action than the prompt can keep. Once it has one it keeps one (but for a rebuild from its first chapter).
        return DmPrompts.ActionReadLimit(input, round, acting, contextSize, DmPrompts.ReplyReserve(contextSize, options.Value.DmMaxTokens), perToken,
            await rounds.CheckOutcomesAsync(adventure.Id, round, ct), CastChanges.For(cast, round), await chapters.HasSynopsisAsync(adventure.Id, ct),
            await rounds.ActorsAsync(adventure.Id, round - PromptBudget.VerbatimRounds, round, ct));
    }

    /// <summary>
    /// For the host only (players: <c>not_host</c>; others: NotFound): the smallest context with a usable DM prompt for the adventure as it is now
    /// (#19, <see cref="DmPrompts.AdventureMinimumContext"/>: its settings, characters and NPCs, its bible at its full share), by its provider's
    /// calibration, and that provider's context (none without a provider). The host's adventure page warns when the provider's is smaller.
    /// </summary>
    public async Task<Outcome<DmContextCheck>> ContextCheckAsync(long userId, long id, CancellationToken ct = default)
    {
        switch (await adventures.RoleAsync(id, userId, ct))
        {
            case AdventureRole.Host:
                break;
            case AdventureRole.Player:
                return Outcome<DmContextCheck>.NotHost();
            default:
                return Outcome<DmContextCheck>.NotFound();
        }
        if (await adventures.GetAsync(id, ct) is not { } adventure)
        {
            return Outcome<DmContextCheck>.NotFound();
        }
        var provider = adventure.Settings.ProviderId is { } providerId ? await providers.GetAsync(providerId, ct) : null;
        var perToken = provider is null
            ? TokenEstimates.Seed(adventure.Language)
            : await calibration.CharsPerTokenAsync(provider.Id, provider.NarrationModel, adventure.Language, ct);
        var input = OpeningInput.From(adventure, await characters.ListAsync(adventure.Id, ct));
        var limit = provider is null
            ? 0
            : DmPrompts.ActionReadLimit(input, 1, [.. input.Characters.Select(c => new RevealedAction(null, c.Name, false, ""))], provider.ContextSize,
                DmPrompts.ReplyReserve(provider.ContextSize, options.Value.DmMaxTokens), perToken, synopsis: await chapters.HasSynopsisAsync(adventure.Id, ct));
        return Outcome<DmContextCheck>.Ok(new DmContextCheck(DmPrompts.AdventureMinimumContext(input, options.Value.DmMaxTokens, perToken),
            provider?.ContextSize, limit));
    }

    /// <summary>
    /// At startup, before the server takes requests: condense jobs that a server stop cut short are recorded as failed, except those of
    /// actions still in an open player phase, which start once more (ADR-0016). An action that no longer needs condensing (the read
    /// limit grew meanwhile, so the DM reads it whole) gets no condensed version, as if it had been saved now. Returns how many failed,
    /// how many started again and how many no longer need one.
    /// </summary>
    public async Task<(int Failed, int Resumed, int Unneeded)> RecoverCondensingAsync(CancellationToken ct = default)
    {
        var (failed, resume) = await rounds.RecoverCondensingAsync(ct);
        var resumed = 0;
        var unneeded = 0;
        foreach (var job in resume)
        {
            var adventure = await adventures.GetAsync(job.AdventureId, ct);
            var limit = adventure is null ? 0 : await ReadLimitAsync(adventure, job.Round, ct);
            if (limit > 0 && Length(job.Text) <= limit)
            {
                await rounds.DropCondensingAsync(job.ActionId, job.Version, ct);
                unneeded++;
                continue;
            }
            if (adventure is null || limit <= 0)
            {
                await rounds.RecordCondensedAsync(job.ActionId, job.Version, null, TurnErrors.Interrupted, ct);
                failed++;
                continue;
            }
            condenser.Begin(new CondenseJob(job.AdventureId, job.ActionId, job.Version, adventure.Settings.ProviderId ?? 0, adventure.Language,
                job.CharacterName, job.Text, limit));
            resumed++;
        }
        return (failed, resumed, unneeded);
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
            var now = clock.GetUtcNow();
            // Past the round's turn deadline (#12) this action starts the DM turn: it is the first, or the deadline is just about to fire.
            var deadlinePassed = await deadlineStore.CurrentAsync(id, now) is { } deadline && deadline.Round == round && deadline.Passed(now);
            var (result, events, start, condense, final) = await rounds.SubmitAsync(id, userId, round, text, limit, now, deadlinePassed);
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
            await FinalThenTurnAsync(id, final, start);
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// Part of a command, after its commit: runs the "turn final" jobs of the turn it made final (before anything reads the game state
    /// for the next turn, ADR-0017), then hands the DM turn it started to the runner. A failing hook is recorded and retried by the
    /// dispatcher; it never fails the command or holds the turn back.
    /// </summary>
    private async Task FinalThenTurnAsync(long id, TurnFinal? final, TurnStart? start)
    {
        try
        {
            if (final is not null)
            {
                // The mechanics may make the one character still to act Down or dead (#13); their job then starts the turn itself.
                await finality.RunDueAsync(id);
            }
        }
        finally
        {
            if (start is not null)
            {
                await BeginTurnAsync(id, start);
            }
        }
    }

    /// <summary>
    /// The user's character rolls for check request <see cref="RollRequest.Check"/> of the turn before round <see cref="RollRequest.Round"/>
    /// (#13): the server rolls d20 + the attribute's modifier against the difficulty; the DM never rolls for players. Only the roller sees the
    /// result until the round's DM turn starts. Like the round's first action it closes the edit window of the turn before, so the request it
    /// answers is final. Refused like a submit (<c>not_active</c>, <c>no_character</c>, <c>dm_turn_started</c>, <c>invalid_round</c>,
    /// <c>dm_turn_regenerating</c>), for a dead character (<c>character_dead</c>), a check request that does not ask this character
    /// (<c>no_check</c>) and one rolled already (<c>already_rolled</c>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> RollAsync(long userId, long id, RollRequest request, CancellationToken ct = default)
    {
        if (request.Round is not (> 0 and <= int.MaxValue and var number))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        if (string.IsNullOrWhiteSpace(request.Check) || request.Check.Length > 64)
        {
            return Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.NoCheck);
        }
        var check = request.Check;
        return await queue.RunAsync(id, async () =>
        {
            if (await adventures.RoleAsync(id, userId) is not (AdventureRole.Host or AdventureRole.Player))
            {
                return Outcome<RoundResponse>.NotFound();
            }
            var (result, events, final) = await rounds.RollAsync(id, userId, (int)number, check, dice, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done)
            {
                return Refused(result);
            }
            foreach (var appended in events)
            {
                hub.Publish(id, appended);
            }
            await FinalThenTurnAsync(id, final, null);
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <inheritdoc/>
    public async Task StartIfEveryoneActedAsync(long adventureId)
    {
        var (events, start) = await rounds.StartIfEveryoneActedAsync(adventureId, clock.GetUtcNow());
        foreach (var appended in events)
        {
            hub.Publish(adventureId, appended);
        }
        if (start is not null)
        {
            await BeginTurnAsync(adventureId, start);
        }
    }

    /// <inheritdoc/>
    public async Task StartAtDeadlineAsync(long adventureId, long roundId)
    {
        var (events, start, final) = await rounds.StartAtDeadlineAsync(adventureId, roundId, clock.GetUtcNow());
        foreach (var appended in events)
        {
            hub.Publish(adventureId, appended);
        }
        if (start is not null)
        {
            await FinalThenTurnAsync(adventureId, final, start);
        }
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
    /// are holding back), or retries it after its last attempt failed (the host's Retry, #11: a new attempt from the same actions, which
    /// the DM retries once more by itself after a transient failure). Refused for players (<c>not_host</c>), unless the adventure is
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
            var (result, events, start, final) = await rounds.ForceTurnAsync(id, (int)number, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done || start is null)
            {
                return Refused(result);
            }
            foreach (var appended in events)
            {
                hub.Publish(id, appended);
            }
            await FinalThenTurnAsync(id, final, start);
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// The host regenerates the latest DM turn, of round <paramref name="round"/>, during its edit window (ADR-0017): a new attempt with
    /// the same inputs (the round's actions with their condensed versions, read by #23's rule, the rounds before it), streamed to
    /// everyone; the version shown stays the round's DM turn until the new one is stored, and stays it if the new one fails. Refused for
    /// players (<c>not_host</c>), unless the adventure is Active (<c>not_active</c>), for a final turn (<c>dm_turn_final</c>), while it is
    /// regenerated (<c>dm_turn_regenerating</c>) and for a round without the latest written turn (<c>invalid_round</c>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> RegenerateAsync(long userId, long id, long? round, CancellationToken ct = default)
    {
        if (round is not (>= 0 and <= int.MaxValue and var number))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        return await queue.RunAsync(id, async () =>
        {
            if (await RequireHostAsync(userId, id) is { } refused)
            {
                return refused;
            }
            var (result, job, appended) = await turns.RegenerateAsync(id, (int)number, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done || job is null || appended is null)
            {
                return Refused(result);
            }
            hub.Publish(id, appended);
            // The round's actions are final: they are read as recorded when its DM turn started, with their condensed versions.
            await BeginTurnAsync(id, new TurnStart(job, job.Round == 0 ? [] : await rounds.ActionsOfRoundAsync(job.RoundId),
                await rounds.CheckOutcomesAsync(id, job.RoundId, job.Round)));
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>
    /// The host replaces the text of the latest DM turn, of round <see cref="TurnEditRequest.Round"/>, during its edit window: stored
    /// verbatim as a new attempt that everyone sees and later prompts read as the DM's (ADR-0017); no LLM call. Refused like
    /// <see cref="RegenerateAsync"/> (but allowed while Paused), without <see cref="TurnEditRequest.Attempt"/> (<c>invalid_attempt</c>), when
    /// it is not the version that is the turn now (<c>dm_turn_changed</c>: a regeneration or another edit came in between), and when the
    /// text is empty
    /// (<c>invalid_dm_turn</c>), longer than <see cref="DmTurnMax"/> code points (<c>dm_turn_too_long</c>) or holds control characters other
    /// than line breaks and tabs. Bidirectional override and isolate characters are removed, as in OOC chat; nothing else is changed:
    /// the story renders the text as the same sanitized Markdown as every DM turn. Mechanical tags in the text are parsed like the DM's and
    /// stored apart (ADR-0019); one that does not parse is refused (<c>invalid_mechanical_tag</c>).
    /// </summary>
    public async Task<Outcome<RoundResponse>> EditTurnAsync(long userId, long id, TurnEditRequest request, CancellationToken ct = default)
    {
        if (request.Round is not (>= 0 and <= int.MaxValue and var number))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        if (request.Attempt is not (>= 1 and <= int.MaxValue and var basedOn))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidAttempt);
        }
        var text = WithoutBidiControls(request.Text ?? "");
        if (!OocText.HasVisibleText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidDmTurn);
        }
        if (Length(text) > DmTurnMax)
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.DmTurnTooLong);
        }
        if (!AdventureRules.IsCleanText(text))
        {
            return Outcome<RoundResponse>.Fail(Failure.Invalid, AdventureErrors.InvalidCharacters);
        }
        return await queue.RunAsync(id, async () =>
        {
            if (await RequireHostAsync(userId, id) is { } refused)
            {
                return refused;
            }
            // The host may write tags too; they are parsed like the DM's, but a broken one is refused rather than extracted (no LLM call here).
            var parsed = MechanicalTags.Parse(text);
            if (parsed.Malformed)
            {
                return Outcome<RoundResponse>.Fail(Failure.Invalid, MechanicsErrors.InvalidTag);
            }
            if (!OocText.HasVisibleText(parsed.Narration))
            {
                return Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidDmTurn);
            }
            var (result, appended) = await turns.EditAsync(id, (int)number, (int)basedOn, parsed.Narration, parsed.Tags, clock.GetUtcNow());
            if (result != RoundStore.PlayResult.Done || appended is null)
            {
                return Refused(result);
            }
            hub.Publish(id, appended);
            return await GetRoundAsync(userId, id);
        }, ct);
    }

    /// <summary>The text without bidirectional override and isolate characters (U+202A–U+202E, U+2066–U+2069), which could disguise it.</summary>
    private static string WithoutBidiControls(string text) =>
        string.Concat(text.Where(c => c is not ((>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))));

    /// <summary>Null for the host; the refusal for everyone else (players: <c>not_host</c>; others: NotFound).</summary>
    private async Task<Outcome<RoundResponse>?> RequireHostAsync(long userId, long id) =>
        await adventures.RoleAsync(id, userId) switch
        {
            AdventureRole.Host => null,
            AdventureRole.Player => Outcome<RoundResponse>.NotHost(),
            _ => Outcome<RoundResponse>.NotFound(),
        };

    /// <summary>
    /// Part of the command that started the turn, after its commit: reads what the turn is written from (the settings, the campaign
    /// bible as it is now, the player characters, the NPCs and the changes to the cast dated to the round (#14), and the recent rounds),
    /// then hands the attempt to the runner. If anything fails
    /// here, the attempt is recorded as failed (<c>server_error</c>) like a failed LLM call before the error goes on to the caller,
    /// so the round never waits for work that was never started, and the host can start it again.
    /// </summary>
    private async Task BeginTurnAsync(long id, TurnStart start)
    {
        // The player phase is over (or the turn before is regenerated): no deadline runs until the next phase opens.
        deadlines.Cancel(id);
        var handedOver = false;
        try
        {
            await HandOverAsync(id, start);
            handedOver = true;
        }
        finally
        {
            if (!handedOver)
            {
                await FailHandOverAsync(id, start.Job);
            }
        }
    }

    /// <summary>
    /// Records an attempt that could not be handed to the runner as failed. After a failed regeneration the next round's player phase goes on,
    /// and with it its turn deadline (#12), which the start of the regeneration had stopped.
    /// </summary>
    private async Task FailHandOverAsync(long id, TurnJob job)
    {
        if (await turns.FailTurnAsync(job, TurnErrors.ServerError, clock.GetUtcNow()) is { } failed)
        {
            hub.Publish(id, failed);
        }
        if (job.Regeneration)
        {
            await deadlines.ScheduleAsync(id);
        }
    }

    private async Task HandOverAsync(long id, TurnStart start)
    {
        var adventure = await adventures.GetAsync(id) ?? throw new InvalidOperationException("The adventure is gone.");
        var providerId = adventure.Settings.ProviderId ?? 0;
        if (start.Job.Round == 0)
        {
            // Regenerating the opening: its own prompt, with the campaign bible as it is now.
            runner.BeginOpening(start.Job, providerId, OpeningInput.From(adventure, await characters.ListAsync(id)),
                (await turns.GetBibleAsync(id))?.Text ?? string.Empty);
            return;
        }
        runner.Begin(start.Job, providerId, await TurnInputAsync(adventure, start.Job.Round, start.Actions, start.Checks));
    }

    /// <summary>
    /// What the DM turn of round <paramref name="round"/> is written from (<see cref="TurnInput"/>, without its memory, which the runner reads once
    /// the turn has waited for the Archivist): the settings, the campaign bible as it is now, the player characters, the NPCs and the changes to the
    /// cast dated to the round (#14), the recent rounds, and the provider's context and calibration. Also the memory test harness's probes
    /// (#25), so they read exactly what a turn reads.
    /// </summary>
    internal async Task<TurnInput> TurnInputAsync(Adventure adventure, int round, IReadOnlyList<RevealedAction> actions, IReadOnlyList<CheckOutcome>? checks,
        CancellationToken ct = default)
    {
        var id = adventure.Id;
        var (contextSize, perToken) = await NarrationAsync(adventure.Settings.ProviderId ?? 0, adventure.Language, ct);
        var maxTokens = DmPrompts.ReplyReserve(contextSize, options.Value.DmMaxTokens);
        // More than can fit by any estimate (a calibrated ratio stays below 6): the prompt trims further.
        var historyChars = Math.Max(0, contextSize - maxTokens) * 6;
        var cast = await characters.ListAsync(id, ct);
        return new TurnInput(
            OpeningInput.From(adventure, cast),
            (await turns.GetBibleAsync(id, ct))?.Text ?? string.Empty,
            round,
            await rounds.HistoryAsync(id, round, historyChars, ct),
            actions,
            contextSize,
            maxTokens,
            checks,
            CastChanges.For(cast, round),
            perToken);
    }

    /// <summary>
    /// The context size of the adventure's provider and its narration model's calibrated characters per token in <paramref name="language"/>
    /// (ADR-0025); the default of a new provider and the seed if it has none (the call then fails).
    /// </summary>
    private async Task<(int ContextSize, double CharsPerToken)> NarrationAsync(long? providerId, string language, CancellationToken ct = default) =>
        providerId is { } provider && await providers.GetAsync(provider, ct) is { } found
            ? (found.ContextSize, await calibration.CharsPerTokenAsync(found.Id, found.NarrationModel, language, ct))
            : (8192, TokenEstimates.Seed(language));

    private static Outcome<RoundResponse> Refused(RoundStore.PlayResult result) => result switch
    {
        RoundStore.PlayResult.Finished => Outcome<RoundResponse>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
        RoundStore.PlayResult.NotActive => Outcome<RoundResponse>.Fail(Failure.Conflict, TurnErrors.NotActive),
        RoundStore.PlayResult.NoCharacter => Outcome<RoundResponse>.Fail(Failure.Forbidden, PlayErrors.NoCharacter),
        RoundStore.PlayResult.DmTurnStarted => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnStarted),
        RoundStore.PlayResult.InvalidRound => Outcome<RoundResponse>.Fail(Failure.Invalid, PlayErrors.InvalidRound),
        RoundStore.PlayResult.NotCondensed => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.ActionNotCondensed),
        RoundStore.PlayResult.Regenerating => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnRegenerating),
        RoundStore.PlayResult.Final => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnFinal),
        RoundStore.PlayResult.Changed => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.DmTurnChanged),
        RoundStore.PlayResult.CharacterDead => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.CharacterDead),
        RoundStore.PlayResult.CharacterDown => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.CharacterDown),
        RoundStore.PlayResult.NoCheck => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.NoCheck),
        RoundStore.PlayResult.AlreadyRolled => Outcome<RoundResponse>.Fail(Failure.Conflict, PlayErrors.AlreadyRolled),
        _ => Outcome<RoundResponse>.NotFound(),
    };
}
