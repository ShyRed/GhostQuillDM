using GhostQuillDM.Accounts;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Adventures;

/// <summary>Why an adventure operation was refused; the web layer maps it to a status code.</summary>
public enum Failure { None, NotFound, NotHost, Forbidden, Invalid, Conflict, TooMany }

public readonly record struct Outcome<T>(T? Value, Failure Failure = Failure.None, string? Error = null, int? Limit = null,
    IReadOnlyList<string>? Fields = null)
{
    public static Outcome<T> Ok(T value) => new(value);

    public static Outcome<T> Fail(Failure failure, string error, int? limit = null) => new(default, failure, error, limit);

    /// <summary>Users who are neither host nor player learn nothing about an adventure, not even that it exists.</summary>
    public static Outcome<T> NotFound() => Fail(Failure.NotFound, ErrorCodes.NotFound);

    public static Outcome<T> NotHost() => Fail(Failure.NotHost, AdventureErrors.NotHost);
}

/// <summary>
/// One adventure with the viewer's role, its players and join requests. <see cref="MaxPlayersLimit"/> is the highest
/// max players the host may save now (<see cref="AdventureRules.MaxPlayersLimit"/>). <see cref="StartFailure"/> says why the
/// last start failed, while the adventure is back in Setup because of it.
/// </summary>
public sealed record AdventureDetails(
    Adventure Adventure,
    AdventureRole Role,
    IReadOnlyList<Player> Players,
    IReadOnlyList<JoinRequest> JoinRequests,
    int MaxPlayersLimit,
    StartFailure? StartFailure = null,
    IReadOnlyList<Player>? Blocked = null);

/// <summary>
/// Creating, configuring, inviting, joining and deleting adventures (docs/spec.md §3). Free of HTTP: every method takes the
/// acting user's id and decides by their role in the adventure. Every change to an existing adventure runs as a command through
/// its <see cref="AdventureCommandQueue"/>, and checks the user's role inside the command.
/// </summary>
public sealed class AdventureService(AdventureStore store, SettingsStore settings, TurnStore turns, DmWork dm, ActionCondenser condenser,
    TurnDeadlines deadlines, AdventureCommandQueue queue, FeedHub feed, CallLogStore callLog, IRoundStarter rounds, UserStore users, TurnFinality finality, TimeProvider clock,
    ILogger<AdventureService> logger)
{
    public async Task<Outcome<AdventureDetails>> CreateAsync(long userId, string? title, string? language, CancellationToken ct = default)
    {
        if (!AdventureRules.IsValidTitle(title))
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.InvalidTitle);
        }
        if (!Languages.IsSupported(language))
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.InvalidAdventureLanguage);
        }
        var maxPlayers = Math.Min(AdventureRules.DefaultMaxPlayers, await settings.GetMaxPlayersCeilingAsync(ct));
        var id = await store.CreateAsync(userId, title!.Trim(), language!, maxPlayers, AdventureRules.DefaultAttributes(language!),
            clock.GetUtcNow(), ct);
        return await GetAsync(userId, id, ct);
    }

    public async Task<List<AdventureSummary>> ListAsync(long userId, CancellationToken ct = default) =>
        await store.ListForUserAsync(userId, ct);

    /// <summary>The adventure as its host or one of its players sees it; everyone else, a user with a join request included, gets NotFound.</summary>
    public async Task<Outcome<AdventureDetails>> GetAsync(long userId, long id, CancellationToken ct = default)
    {
        var role = await store.RoleAsync(id, userId, ct);
        if (role is not (AdventureRole.Host or AdventureRole.Player) || await store.GetAsync(id, ct) is not { } adventure)
        {
            return Outcome<AdventureDetails>.NotFound();
        }
        var limit = AdventureRules.MaxPlayersLimit(await settings.GetMaxPlayersCeilingAsync(ct), adventure.Settings.MaxPlayers);
        return Outcome<AdventureDetails>.Ok(new AdventureDetails(
            adventure, role, await store.PlayersAsync(id, ct), await store.JoinRequestsAsync(id, ct), limit,
            adventure.State == AdventureState.Setup ? await turns.StartFailureAsync(id, ct) : null,
            role == AdventureRole.Host ? await store.BlockedAsync(id, ct) : null));
    }

    /// <summary>
    /// The adventure's token totals for its host (#29), pruned calls included; never the calls themselves, which only admins read
    /// (ADR-0020). A player gets NotHost, everyone else NotFound.
    /// </summary>
    public async Task<Outcome<UsageTotals>> GetUsageAsync(long userId, long id, CancellationToken ct = default)
    {
        var host = await RequireHostAsync<UsageTotals>(userId, id, ct);
        return host.Failure == Failure.None ? Outcome<UsageTotals>.Ok(await callLog.AdventureUsageAsync(id, ct)) : host;
    }

    /// <summary>The host replaces the settings; only in Setup, and never changing the adventure language.</summary>
    public Task<Outcome<AdventureDetails>> UpdateSettingsAsync(long userId, long id, AdventureSettingsInput input, CancellationToken ct = default) =>
        queue.RunAsync(id, () => SaveSettingsAsync(userId, id, adventure => input.Language is not null && input.Language != adventure.Language
            ? Outcome<AdventureSettingsInput>.Fail(Failure.Invalid, AdventureErrors.AdventureLanguageFixed)
            : Outcome<AdventureSettingsInput>.Ok(input)), ct);

    /// <summary>
    /// The host changes single settings (ADR-0033); only in Setup. All of them are saved or none: <c>settings_changed</c> names those somebody
    /// else changed since the host saw them. Reading and writing in one command, so two saves at the same moment cannot pass each other.
    /// </summary>
    public Task<Outcome<AdventureDetails>> ChangeSettingsAsync(long userId, long id, AdventureSettingsChanges changes, CancellationToken ct = default) =>
        queue.RunAsync(id, () => SaveSettingsAsync(userId, id, adventure =>
        {
            var (conflicts, changed) = changes.ApplyTo(adventure.Settings);
            return conflicts.Count == 0
                ? Outcome<AdventureSettingsInput>.Ok(changed)
                : new Outcome<AdventureSettingsInput>(null, Failure.Conflict, AdventureErrors.SettingsChanged, Fields: conflicts);
        }), ct);

    /// <summary>Part of a settings command: checks and stores the settings <paramref name="next"/> makes of the adventure as it is now.</summary>
    private async Task<Outcome<AdventureDetails>> SaveSettingsAsync(long userId, long id, Func<Adventure, Outcome<AdventureSettingsInput>> next)
    {
        var current = await GetAsync(userId, id);
        if (current.Value is not { } details)
        {
            return current;
        }
        if (details.Role != AdventureRole.Host)
        {
            return Outcome<AdventureDetails>.NotHost();
        }
        if (details.Adventure.State != AdventureState.Setup)
        {
            return Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.NotInSetup);
        }
        var asked = next(details.Adventure);
        if (asked.Value is not { } input)
        {
            return new Outcome<AdventureDetails>(null, asked.Failure, asked.Error, Fields: asked.Fields);
        }
        var (error, checkedSettings) = AdventureRules.Check(input, details.MaxPlayersLimit);
        if (error is not null)
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, error);
        }
        return await store.UpdateSettingsAsync(id, checkedSettings!) switch
        {
            AdventureStore.UpdateResult.Done => await GetAsync(userId, id),
            AdventureStore.UpdateResult.UnknownProvider => Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.UnknownProvider),
            AdventureStore.UpdateResult.BelowPlayers => Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.MaxPlayersBelowPlayers),
            AdventureStore.UpdateResult.NotInSetup => Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.NotInSetup),
            _ => Outcome<AdventureDetails>.NotFound(),
        };
    }

    /// <summary>
    /// The host sets the adventure's provider. Unlike the other settings this works after the start too (Active or Paused), so an
    /// adventure whose provider was deleted can go on; a running call keeps its provider, the next one uses the new. Memory work that waited for a
    /// provider runs soon after (#90; not needed in <see cref="UpdateSettingsAsync"/> and
    /// <see cref="ChangeSettingsAsync"/>: in Setup no turn is final yet, so there is none).
    /// </summary>
    public Task<Outcome<AdventureDetails>> SetProviderAsync(long userId, long id, long? providerId, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<AdventureDetails>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            if (providerId is not { } provider)
            {
                return Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.UnknownProvider);
            }
            var result = await store.SetProviderAsync(id, provider);
            if (result == AdventureStore.ProviderResult.Done)
            {
                finality.ProviderChosen(id);
            }
            return result switch
            {
                AdventureStore.ProviderResult.Done => await GetAsync(userId, id),
                AdventureStore.ProviderResult.Finished => Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
                AdventureStore.ProviderResult.UnknownProvider => Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.UnknownProvider),
                _ => Outcome<AdventureDetails>.NotFound(),
            };
        }, ct);

    public Task<Outcome<string>> RegenerateInviteCodeAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<string>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            return await store.RegenerateInviteCodeAsync(id) switch
            {
                null => Outcome<string>.NotFound(),
                "" => Outcome<string>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
                var code => Outcome<string>.Ok(InviteCodes.Display(code)),
            };
        }, ct);

    /// <summary>Creates a join request by invite code. Asking again while a request waits is not an error.</summary>
    public async Task<Outcome<(long AdventureId, string Title)>> JoinAsync(long userId, string? code, CancellationToken ct = default)
    {
        if (InviteCodes.Normalize(code) is not { } normalized)
        {
            return Outcome<(long, string)>.Fail(Failure.NotFound, AdventureErrors.InvalidInviteCode);
        }
        if (await store.FindIdByInviteCodeAsync(normalized, ct) is not { } adventureId)
        {
            return Outcome<(long, string)>.Fail(Failure.NotFound, AdventureErrors.InvalidInviteCode);
        }
        // The command checks the code again, for this adventure only: the host may have replaced it while this request waited.
        var (result, id, title) = await queue.RunAsync(adventureId,
            () => store.RequestJoinAsync(adventureId, normalized, userId, clock.GetUtcNow()), ct);
        return result switch
        {
            AdventureStore.JoinResult.Requested or AdventureStore.JoinResult.AlreadyRequested => Outcome<(long, string)>.Ok((id, title)),
            // With its id: they may open it.
            AdventureStore.JoinResult.AlreadyPlayer => new Outcome<(long, string)>((id, title), Failure.Conflict, AdventureErrors.AlreadyJoined),
            AdventureStore.JoinResult.Full => Outcome<(long, string)>.Fail(Failure.Conflict, AdventureErrors.AdventureFull),
            AdventureStore.JoinResult.Finished => Outcome<(long, string)>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
            AdventureStore.JoinResult.Blocked => Outcome<(long, string)>.Fail(Failure.Forbidden, AdventureErrors.JoinBlocked),
            _ => Outcome<(long, string)>.Fail(Failure.NotFound, AdventureErrors.InvalidInviteCode),
        };
    }

    public Task<Outcome<bool>> DecideJoinRequestAsync(long userId, long id, long requesterId, bool approve, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<bool>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            if (!approve)
            {
                return await store.RejectAsync(id, requesterId) ? Outcome<bool>.Ok(true) : Outcome<bool>.NotFound();
            }
            var (result, appended) = await store.ApproveAsync(id, requesterId, clock.GetUtcNow());
            if (appended is not null)
            {
                feed.Publish(id, appended);
            }
            return result switch
            {
                AdventureStore.DecideResult.Done => Outcome<bool>.Ok(true),
                AdventureStore.DecideResult.Full => Outcome<bool>.Fail(Failure.Conflict, AdventureErrors.AdventureFull),
                _ => Outcome<bool>.NotFound(),
            };
        }, ct);

    /// <summary>
    /// A player leaves the adventure (#14): their character is written out (the host may make it an NPC until the DM's next turn starts), and
    /// they lose access at once. The host cannot leave (<c>host_cannot_leave</c>): they finish or delete the adventure instead. Everyone else
    /// who is not a player gets NotFound.
    /// </summary>
    public Task<Outcome<bool>> LeaveAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () => await store.RoleAsync(id, userId) switch
        {
            AdventureRole.Host => Outcome<bool>.Fail(Failure.Conflict, AdventureErrors.HostCannotLeave),
            AdventureRole.Player => await RemoveAsync(id, userId, kicked: false, npc: false, block: false),
            _ => Outcome<bool>.NotFound(),
        }, ct);

    /// <summary>
    /// The host kicks a player (#14): their character is written out, or kept as an NPC if <paramref name="npc"/>; with <paramref name="block"/>
    /// they cannot ask to join again until the host clears it. The host cannot kick themself (<c>cannot_kick_host</c>); a user who is not a
    /// player is NotFound (a join request is rejected instead).
    /// </summary>
    public Task<Outcome<bool>> KickAsync(long userId, long id, long playerId, bool npc, bool block, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<bool>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            return playerId == userId
                ? Outcome<bool>.Fail(Failure.Conflict, AdventureErrors.CannotKickHost)
                : await RemoveAsync(id, playerId, kicked: true, npc, block);
        }, ct);

    /// <summary>
    /// An admin deletes a user (spec §2). Refused while that would leave no active admin or the user hosts an adventure others take part in.
    /// Deleting them takes them out of every adventure they play in that is not finished, fully like leaving (#14, ADR-0022): their character is
    /// written out and their unrevealed action and rolls go with the deletion; then, in each adventure's queue, everyone is told
    /// (<c>player_left</c>), their streams end at once, the condense jobs of the dropped actions stop, and the round's DM turn starts if everyone
    /// left who can act has acted.
    /// </summary>
    public async Task<UserStore.ChangeResult> DeleteUserAsync(long userId, CancellationToken ct = default)
    {
        var (result, departures) = await users.DeleteWithDeparturesAsync(userId, ct);
        foreach (var departure in departures)
        {
            var id = departure.AdventureId;
            // The user is gone already: finish their leaving even if this request is cancelled now. Each follow-up runs on its own, so one that
            // fails (logged with its exception type only) neither fails the request nor skips the others or the other adventures; the same goes
            // for the adventure's command as a whole (e.g. cancelled while the server stops).
            await FollowUpAsync(id, "its command", () => queue.RunAsync(id, async () =>
            {
                FeedEvent? appended = null;
                await FollowUpAsync(id, "telling everyone", async () => appended = await store.RecordDeletedPlayerAsync(departure, userId, clock.GetUtcNow()));
                await FollowUpAsync(id, "ending their streams", () =>
                {
                    feed.CloseUser(id, userId);
                    return Task.CompletedTask;
                });
                foreach (var action in departure.Character?.DroppedActions ?? [])
                {
                    await FollowUpAsync(id, "stopping a condense job", () =>
                    {
                        condenser.Cancel(action);
                        return Task.CompletedTask;
                    });
                }
                if (appended is not null)
                {
                    await FollowUpAsync(id, "publishing the event", () =>
                    {
                        feed.Publish(id, appended);
                        return Task.CompletedTask;
                    });
                }
                await FollowUpAsync(id, "starting the round", () => rounds.StartIfEveryoneActedAsync(id));
                return true;
            }, CancellationToken.None));
        }
        return result;
    }

    /// <summary>One follow-up of a user's deletion in an adventure; a failure is logged with the exception's type only (its message may quote text).</summary>
    private async Task FollowUpAsync(long adventureId, string what, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // The server is stopping (the work itself runs without a token): the user is gone already, and the other follow-ups still get their turn.
            logger.LogInformation("Deleting a user: {What} was cancelled in adventure {Adventure}.", what, adventureId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Deleting a user: {What} failed in adventure {Adventure} with {Exception}.", what, adventureId, ex.GetType().Name);
        }
    }

    /// <summary>The host lets a blocked user ask to join again (#14).</summary>
    public Task<Outcome<bool>> UnblockAsync(long userId, long id, long blockedId, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<bool>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            return await store.UnblockAsync(id, blockedId) ? Outcome<bool>.Ok(true) : Outcome<bool>.NotFound();
        }, ct);

    /// <summary>
    /// Part of a leave or kick command: takes the player out, ends the player's open streams at once (the streams' own re-check would only
    /// notice at the next keep-alive), so not even the event about it reaches them, then tells everyone, stops the condense jobs of their dropped
    /// action, and starts the round's DM turn if
    /// everyone left who can act has acted.
    /// </summary>
    private async Task<Outcome<bool>> RemoveAsync(long id, long userId, bool kicked, bool npc, bool block)
    {
        var (result, removal) = await store.RemovePlayerAsync(id, userId, kicked, npc, block, clock.GetUtcNow());
        if (removal is null)
        {
            return result switch
            {
                AdventureStore.RemoveResult.Host => Outcome<bool>.Fail(Failure.Conflict, kicked ? AdventureErrors.CannotKickHost : AdventureErrors.HostCannotLeave),
                AdventureStore.RemoveResult.Finished => Outcome<bool>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
                _ => Outcome<bool>.NotFound(),
            };
        }
        AfterRemoval(id, userId, removal.DroppedActions);
        feed.Publish(id, removal.Event);
        await rounds.StartIfEveryoneActedAsync(id);
        return Outcome<bool>.Ok(true);
    }

    /// <summary>Ends a departed player's open streams at once and stops the condense jobs of the actions they took along.</summary>
    private void AfterRemoval(long id, long userId, IReadOnlyList<long> droppedActions)
    {
        feed.CloseUser(id, userId);
        foreach (var action in droppedActions)
        {
            condenser.Cancel(action);
        }
    }

    /// <summary>The host deletes their adventure.</summary>
    public Task<Outcome<bool>> DeleteAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<bool>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            return await DeleteCommandAsync(id) ? Outcome<bool>.Ok(true) : Outcome<bool>.NotFound();
        }, ct);

    public Task<List<AdminAdventureSummary>> ListAllAsync(CancellationToken ct = default) => store.ListAllAsync(ct);

    /// <summary>An admin deletes any adventure, whether or not they play in it.</summary>
    public Task<bool> AdminDeleteAsync(long id, CancellationToken ct = default) => queue.RunAsync(id, () => DeleteCommandAsync(id), ct);

    /// <summary>
    /// Deletes the adventure, ends its open streams, cancels the DM's LLM work in progress (a start or a DM turn) and its turn deadline's timer.
    /// Commands queued behind the delete find the adventure gone; streams reconnecting get 404.
    /// </summary>
    private async Task<bool> DeleteCommandAsync(long id)
    {
        var deleted = await store.DeleteAsync(id);
        feed.CloseAdventure(id);
        dm.Cancel(id);
        condenser.CancelAdventure(id);
        deadlines.Cancel(id);
        return deleted;
    }

    private async Task<Outcome<T>> RequireHostAsync<T>(long userId, long id, CancellationToken ct = default) =>
        await store.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => new Outcome<T>(),
            AdventureRole.Player => Outcome<T>.NotHost(),
            _ => Outcome<T>.NotFound(),
        };
}
