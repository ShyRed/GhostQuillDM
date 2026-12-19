using GhostQuillDM.Accounts;
using GhostQuillDM.Data;

namespace GhostQuillDM.Adventures;

/// <summary>Why an adventure operation was refused; the web layer maps it to a status code.</summary>
public enum Failure { None, NotFound, NotHost, Forbidden, Invalid, Conflict }

public readonly record struct Outcome<T>(T? Value, Failure Failure = Failure.None, string? Error = null)
{
    public static Outcome<T> Ok(T value) => new(value);

    public static Outcome<T> Fail(Failure failure, string error) => new(default, failure, error);

    /// <summary>Users who are neither host nor player learn nothing about an adventure, not even that it exists.</summary>
    public static Outcome<T> NotFound() => Fail(Failure.NotFound, ErrorCodes.NotFound);

    public static Outcome<T> NotHost() => Fail(Failure.NotHost, AdventureErrors.NotHost);
}

/// <summary>
/// One adventure with the viewer's role, its players and join requests. <see cref="MaxPlayersLimit"/> is the highest
/// max players the host may save now (<see cref="AdventureRules.MaxPlayersLimit"/>).
/// </summary>
public sealed record AdventureDetails(
    Adventure Adventure,
    AdventureRole Role,
    IReadOnlyList<Player> Players,
    IReadOnlyList<JoinRequest> JoinRequests,
    int MaxPlayersLimit);

/// <summary>
/// Creating, configuring, inviting, joining and deleting adventures (docs/spec.md §3). Free of HTTP: every method takes the
/// acting user's id and decides by their role in the adventure.
/// </summary>
public sealed class AdventureService(AdventureStore store, SettingsStore settings, TimeProvider clock)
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
            adventure, role, await store.PlayersAsync(id, ct), await store.JoinRequestsAsync(id, ct), limit));
    }

    /// <summary>The host replaces the settings; only in Setup, and never changing the adventure language.</summary>
    public async Task<Outcome<AdventureDetails>> UpdateSettingsAsync(long userId, long id, AdventureSettingsInput input, CancellationToken ct = default)
    {
        var current = await GetAsync(userId, id, ct);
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
        if (input.Language is not null && input.Language != details.Adventure.Language)
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.AdventureLanguageFixed);
        }
        var (error, checkedSettings) = AdventureRules.Check(input, details.MaxPlayersLimit);
        if (error is not null)
        {
            return Outcome<AdventureDetails>.Fail(Failure.Invalid, error);
        }
        return await store.UpdateSettingsAsync(id, checkedSettings!, ct) switch
        {
            AdventureStore.UpdateResult.Done => await GetAsync(userId, id, ct),
            AdventureStore.UpdateResult.UnknownProvider => Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.UnknownProvider),
            AdventureStore.UpdateResult.BelowPlayers => Outcome<AdventureDetails>.Fail(Failure.Invalid, AdventureErrors.MaxPlayersBelowPlayers),
            AdventureStore.UpdateResult.NotInSetup => Outcome<AdventureDetails>.Fail(Failure.Conflict, AdventureErrors.NotInSetup),
            _ => Outcome<AdventureDetails>.NotFound(),
        };
    }

    public async Task<Outcome<string>> RegenerateInviteCodeAsync(long userId, long id, CancellationToken ct = default)
    {
        var host = await RequireHostAsync<string>(userId, id, ct);
        if (host.Failure != Failure.None)
        {
            return host;
        }
        return await store.RegenerateInviteCodeAsync(id, ct) is { } code
            ? Outcome<string>.Ok(InviteCodes.Display(code))
            : Outcome<string>.NotFound();
    }

    /// <summary>Creates a join request by invite code. Asking again while a request waits is not an error.</summary>
    public async Task<Outcome<(long AdventureId, string Title)>> JoinAsync(long userId, string? code, CancellationToken ct = default)
    {
        if (InviteCodes.Normalize(code) is not { } normalized)
        {
            return Outcome<(long, string)>.Fail(Failure.NotFound, AdventureErrors.InvalidInviteCode);
        }
        var (result, id, title) = await store.RequestJoinAsync(normalized, userId, clock.GetUtcNow(), ct);
        return result switch
        {
            AdventureStore.JoinResult.Requested or AdventureStore.JoinResult.AlreadyRequested => Outcome<(long, string)>.Ok((id, title)),
            AdventureStore.JoinResult.AlreadyPlayer => Outcome<(long, string)>.Fail(Failure.Conflict, AdventureErrors.AlreadyJoined),
            AdventureStore.JoinResult.Full => Outcome<(long, string)>.Fail(Failure.Conflict, AdventureErrors.AdventureFull),
            _ => Outcome<(long, string)>.Fail(Failure.NotFound, AdventureErrors.InvalidInviteCode),
        };
    }

    public async Task<Outcome<bool>> DecideJoinRequestAsync(long userId, long id, long requesterId, bool approve, CancellationToken ct = default)
    {
        var host = await RequireHostAsync<bool>(userId, id, ct);
        if (host.Failure != Failure.None)
        {
            return host;
        }
        if (!approve)
        {
            return await store.RejectAsync(id, requesterId, ct) ? Outcome<bool>.Ok(true) : Outcome<bool>.NotFound();
        }
        return await store.ApproveAsync(id, requesterId, clock.GetUtcNow(), ct) switch
        {
            AdventureStore.DecideResult.Done => Outcome<bool>.Ok(true),
            AdventureStore.DecideResult.Full => Outcome<bool>.Fail(Failure.Conflict, AdventureErrors.AdventureFull),
            _ => Outcome<bool>.NotFound(),
        };
    }

    /// <summary>The host deletes their adventure.</summary>
    public async Task<Outcome<bool>> DeleteAsync(long userId, long id, CancellationToken ct = default)
    {
        var host = await RequireHostAsync<bool>(userId, id, ct);
        if (host.Failure != Failure.None)
        {
            return host;
        }
        return await store.DeleteAsync(id, ct) ? Outcome<bool>.Ok(true) : Outcome<bool>.NotFound();
    }

    public Task<List<AdventureSummary>> ListAllAsync(CancellationToken ct = default) => store.ListAllAsync(ct);

    /// <summary>An admin deletes any adventure, whether or not they play in it.</summary>
    public Task<bool> AdminDeleteAsync(long id, CancellationToken ct = default) => store.DeleteAsync(id, ct);

    private async Task<Outcome<T>> RequireHostAsync<T>(long userId, long id, CancellationToken ct) =>
        await store.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => new Outcome<T>(),
            AdventureRole.Player => Outcome<T>.NotHost(),
            _ => Outcome<T>.NotFound(),
        };
}
