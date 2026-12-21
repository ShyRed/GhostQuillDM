using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Memory;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// The host's control of an adventure's life (docs/spec.md §3): starting it (Setup → Active, the campaign bible and the opening
/// narration), pausing and resuming it (Active ⇄ Paused) and finishing it (→ Finished, read-only), the turn deadline (#12), plus the
/// campaign bible, which only the host may read and edit. Free of HTTP; every change runs as a command of the adventure (ADR-0010) and checks the
/// user's role inside it.
/// </summary>
public sealed class LifecycleService(
    AdventureService adventures,
    AdventureStore adventureStore,
    TurnStore store,
    OpeningRunner runner,
    DmWork work,
    ActionCondenser condenser,
    TurnFinality finality,
    TurnDeadlineStore deadlineStore,
    TurnDeadlines deadlines,
    IRoundStarter rounds,
    FeedHub hub,
    AdventureCommandQueue queue,
    Db db,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options)
{
    /// <summary>The longest campaign bible the host may save.</summary>
    public const int BibleMax = 20_000;

    /// <summary>
    /// The host starts the adventure from Setup: it becomes Active at once, and the campaign bible and then the opening narration
    /// are generated in the background. Refused without a provider (<c>no_provider</c>), without a character that has a player
    /// (<c>no_characters</c>) or while such a character's attribute values need updating (<c>attributes_need_updating</c>).
    /// </summary>
    public Task<Outcome<AdventureDetails>> StartAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<AdventureDetails>(userId, id);
            if (host.Failure != Failure.None || await adventureStore.GetAsync(id) is not { } adventure)
            {
                return host.Failure != Failure.None ? host : Outcome<AdventureDetails>.NotFound();
            }
            var (result, plan, appended) = await store.StartAsync(id, clock.GetUtcNow());
            switch (result)
            {
                case TurnStore.StartResult.Started when plan is not null && appended is not null:
                    hub.Publish(id, appended);
                    runner.Begin(id, plan, OpeningInput.From(adventure, plan.Characters));
                    return await adventures.GetAsync(userId, id);
                case TurnStore.StartResult.NotFound:
                    return Outcome<AdventureDetails>.NotFound();
                default:
                    return Outcome<AdventureDetails>.Fail(Failure.Conflict, result switch
                    {
                        TurnStore.StartResult.Finished => AdventureErrors.AdventureFinished,
                        TurnStore.StartResult.NoProvider => TurnErrors.NoProvider,
                        TurnStore.StartResult.NoCharacters => TurnErrors.NoCharacters,
                        TurnStore.StartResult.AttributesNeedUpdating => TurnErrors.AttributesNeedUpdating,
                        _ => AdventureErrors.NotInSetup,
                    });
            }
        }, ct);

    /// <summary>Active → Paused (<c>not_active</c> otherwise).</summary>
    public Task<Outcome<AdventureDetails>> PauseAsync(long userId, long id, CancellationToken ct = default) =>
        ChangeAsync(userId, id, [AdventureState.Active], AdventureState.Paused, TurnErrors.NotActive, ct);

    /// <summary>Paused → Active (<c>not_paused</c> otherwise); the round's DM turn starts if everyone who can act has acted meanwhile.</summary>
    public Task<Outcome<AdventureDetails>> ResumeAsync(long userId, long id, CancellationToken ct = default) =>
        ChangeAsync(userId, id, [AdventureState.Paused], AdventureState.Active, TurnErrors.NotPaused, ct);

    /// <summary>
    /// Active or Paused → Finished, for good (<c>not_started</c> from Setup). Waiting join requests are dropped, and a campaign bible
    /// or DM turn still being written (a regeneration too) is dropped and its LLM call cancelled. The latest DM turn, if still in its
    /// edit window, becomes final and its hooks run (ADR-0017).
    /// </summary>
    public Task<Outcome<AdventureDetails>> FinishAsync(long userId, long id, CancellationToken ct = default) =>
        ChangeAsync(userId, id, [AdventureState.Active, AdventureState.Paused], AdventureState.Finished, TurnErrors.NotStarted, ct);

    /// <summary>
    /// The host sets the adventure's turn deadline (#12), or clears it with null: after it, counted from the start of each player phase, the
    /// DM turn starts as if the host forced it. Like the provider it may change in Setup, Active and Paused (<c>adventure_finished</c> once
    /// Finished). A change applies to the phase under way, counted from its start, so a deadline that has passed already starts the turn at
    /// once. Refused outside 5 minutes to 14 days (<c>invalid_turn_deadline</c>; the minimum is <c>GhostQuill:TurnDeadlineMinimum</c>).
    /// </summary>
    public async Task<Outcome<AdventureDetails>> SetTurnDeadlineAsync(long userId, long id, long? seconds, CancellationToken ct = default)
    {
        if (seconds is { } value
            && (value < TurnDeadlines.Minimum(options.Value).TotalSeconds || value > TurnDeadlineStore.Maximum.TotalSeconds))
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, DeadlineErrors.InvalidTurnDeadline);
        }
        return await queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<AdventureDetails>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            var (result, appended) = await deadlineStore.SetAsync(id, seconds, clock.GetUtcNow());
            switch (result)
            {
                case TurnDeadlineStore.SetResult.Done:
                    if (appended is not null)
                    {
                        hub.Publish(id, appended);
                    }
                    await deadlines.ScheduleAsync(id);
                    return await adventures.GetAsync(userId, id);
                case TurnDeadlineStore.SetResult.Finished:
                    return Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished);
                default:
                    return Outcome<AdventureDetails>.NotFound();
            }
        }, ct);
    }

    /// <summary>The campaign bible, for the host only (players get NotHost, everyone else NotFound).</summary>
    public async Task<Outcome<BibleResponse>> GetBibleAsync(long userId, long id, CancellationToken ct = default)
    {
        var host = await RequireHostAsync<BibleResponse>(userId, id, ct);
        if (host.Failure != Failure.None)
        {
            return host;
        }
        return Outcome<BibleResponse>.Ok(await store.GetBibleAsync(id, ct) ?? new BibleResponse("none", string.Empty, null, null));
    }

    /// <summary>The host rewrites the generated campaign bible (<c>bible_not_ready</c> before it exists or while it is generated).</summary>
    public async Task<Outcome<BibleResponse>> UpdateBibleAsync(long userId, long id, string? text, CancellationToken ct = default)
    {
        var bible = text?.Trim() ?? string.Empty;
        if (bible.Length == 0)
        {
            return Outcome<BibleResponse>.Fail(Failure.Invalid, TurnErrors.InvalidBible);
        }
        if (bible.Length > BibleMax)
        {
            return Outcome<BibleResponse>.Fail(Failure.Invalid, TurnErrors.BibleTooLong);
        }
        if (!AdventureRules.IsCleanText(bible))
        {
            return Outcome<BibleResponse>.Fail(Failure.Invalid, AdventureErrors.InvalidCharacters);
        }
        return await queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<BibleResponse>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            return await store.UpdateBibleAsync(id, bible, clock.GetUtcNow()) switch
            {
                TurnStore.BibleResult.Saved => await GetBibleAsync(userId, id),
                TurnStore.BibleResult.Finished => Outcome<BibleResponse>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
                TurnStore.BibleResult.NotReady => Outcome<BibleResponse>.Fail(Failure.Conflict, TurnErrors.BibleNotReady),
                _ => Outcome<BibleResponse>.NotFound(),
            };
        }, ct);
    }

    private Task<Outcome<AdventureDetails>> ChangeAsync(long userId, long id, AdventureState[] from, AdventureState to, string wrongState,
        CancellationToken ct) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<AdventureDetails>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            var (result, events, final) = await store.ChangeStateAsync(id, from, to, clock.GetUtcNow());
            switch (result)
            {
                case TurnStore.ChangeResult.Changed:
                    foreach (var appended in events)
                    {
                        hub.Publish(id, appended);
                    }
                    if (to == AdventureState.Finished)
                    {
                        work.Cancel(id);
                        condenser.CancelAdventure(id);
                        // No DM turn reads its memory any more: its index goes (#20, ADR-0028); a later retrieval would build it again.
                        await MemoryIndex.DropAsync(db, id);
                    }
                    // Finishing may also have queued the close of the last chapter (#22) without a turn becoming final.
                    if (final is not null || to == AdventureState.Finished)
                    {
                        await finality.RunDueAsync(id);
                    }
                    // Pausing and finishing stop the turn deadline's timer; resuming sets it to the time the phase had left.
                    await deadlines.ScheduleAsync(id);
                    if (to == AdventureState.Active)
                    {
                        // While Paused the round may have become complete without starting: the last player still to act left (#14).
                        await rounds.StartIfEveryoneActedAsync(id);
                    }
                    return await adventures.GetAsync(userId, id);
                case TurnStore.ChangeResult.Finished:
                    return Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished);
                case TurnStore.ChangeResult.WrongState:
                    return Outcome<AdventureDetails>.Fail(Failure.Conflict, wrongState);
                default:
                    return Outcome<AdventureDetails>.NotFound();
            }
        }, ct);

    private async Task<Outcome<T>> RequireHostAsync<T>(long userId, long id, CancellationToken ct = default) =>
        await adventureStore.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => new Outcome<T>(),
            AdventureRole.Player => Outcome<T>.NotHost(),
            _ => Outcome<T>.NotFound(),
        };
}
