using System.Runtime.CompilerServices;
using System.Text.Json;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Feed;

/// <summary>The SSE event names of persisted feed events (ADR-0013). Later tickets add theirs here.</summary>
public static class FeedEventTypes
{
    /// <summary>An OOC chat message (<see cref="OocMessage"/>).</summary>
    public const string Ooc = "ooc";
}

/// <summary>The payload of an <see cref="FeedEventTypes.Ooc"/> event. <see cref="Author"/> is the username when it was sent.</summary>
public sealed record OocMessage(long AuthorId, string Author, string Text, DateTimeOffset At);

public static class FeedErrors
{
    public const string InvalidOocMessage = "invalid_ooc_message";
    public const string OocMessageTooLong = "ooc_message_too_long";
    public const string AdventureFinished = "adventure_finished";
    public const string InvalidEventId = "invalid_event_id";
}

/// <summary>
/// The adventure feed (docs/spec.md §5 and §8, ADR-0013): following an adventure's stream with replay, and OOC chat.
/// Free of HTTP: every method takes the acting user's id. Only the host and the players may follow or post; everyone else
/// gets NotFound, as for every other adventure endpoint.
/// </summary>
public sealed class FeedService(
    AdventureStore adventures,
    UserStore users,
    FeedStore store,
    FeedHub hub,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options)
{
    public const int MaxOocLength = 2000;

    /// <summary>Posts an OOC message as a command of the adventure; it reaches every open stream of the adventure.</summary>
    public async Task<Outcome<FeedEvent>> PostOocAsync(long userId, long adventureId, string? text, CancellationToken ct = default)
    {
        var message = text?.Trim();
        if (string.IsNullOrEmpty(message))
        {
            return Outcome<FeedEvent>.Fail(Failure.Invalid, FeedErrors.InvalidOocMessage);
        }
        if (message.Length > MaxOocLength)
        {
            return Outcome<FeedEvent>.Fail(Failure.Invalid, FeedErrors.OocMessageTooLong);
        }
        if (!AdventureRules.IsCleanText(message))
        {
            return Outcome<FeedEvent>.Fail(Failure.Invalid, AdventureErrors.InvalidCharacters);
        }
        // Inside the command the access check and the append see the same adventure: a delete queued first wins.
        return await queue.RunAsync(adventureId, async () =>
        {
            if (await adventures.RoleAsync(adventureId, userId) is not (AdventureRole.Host or AdventureRole.Player)
                || await adventures.GetAsync(adventureId) is not { } adventure
                || await users.FindByIdAsync(userId) is not { } user)
            {
                return Outcome<FeedEvent>.NotFound();
            }
            if (adventure.State == AdventureState.Finished)
            {
                return Outcome<FeedEvent>.Fail(Failure.Conflict, FeedErrors.AdventureFinished);
            }
            var now = clock.GetUtcNow();
            var data = JsonSerializer.Serialize(new OocMessage(userId, user.Username, message, now), AppJsonContext.Default.OocMessage);
            var appended = await store.AppendAsync(adventureId, FeedEventTypes.Ooc, data, now);
            hub.Publish(adventureId, appended);
            return Outcome<FeedEvent>.Ok(appended);
        }, ct);
    }

    /// <summary>
    /// Opens the adventure's stream: first every persisted event after <paramref name="afterId"/> (0 for all), from the database,
    /// then new events as they are appended, each exactly once and in id order. While nothing happens the stream sends
    /// <see cref="FeedEvent.KeepAlive"/>, and before each it checks that the session (<paramref name="securityStamp"/>) is still
    /// valid and the user still the host or a player; if not, the stream ends.
    /// </summary>
    public async Task<Outcome<IAsyncEnumerable<FeedEvent>>> FollowAsync(long userId, string? securityStamp, long adventureId, long afterId,
        CancellationToken ct = default) =>
        await MayFollowAsync(userId, securityStamp, adventureId, ct)
            ? Outcome<IAsyncEnumerable<FeedEvent>>.Ok(Stream(userId, securityStamp, adventureId, afterId, ct))
            : Outcome<IAsyncEnumerable<FeedEvent>>.NotFound();

    private async IAsyncEnumerable<FeedEvent> Stream(long userId, string? securityStamp, long adventureId, long afterId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Subscribe before reading the database: an event committed meanwhile shows up in both and is skipped the second time.
        using var subscription = hub.Subscribe(adventureId);
        // Something to send at once, so the response starts (EventSource reports "open") even when there is nothing to replay.
        yield return FeedEvent.KeepAlive;

        var last = afterId;
        List<FeedEvent> page;
        do
        {
            page = await store.ReadAfterAsync(adventureId, last, ct);
            foreach (var replayed in page)
            {
                yield return replayed;
                last = replayed.Id;
            }
        }
        while (page.Count == FeedStore.PageSize);

        var keepAlive = options.Value.FeedKeepAlive;
        while (true)
        {
            switch (await WaitAsync(subscription, keepAlive, ct))
            {
                case Wake.Ended:
                    yield break;
                case Wake.Idle:
                    if (!await MayFollowAsync(userId, securityStamp, adventureId, ct))
                    {
                        yield break;
                    }
                    yield return FeedEvent.KeepAlive;
                    break;
                default:
                    while (subscription.Events.TryRead(out var live))
                    {
                        if (live.Id > last)
                        {
                            yield return live;
                            last = live.Id;
                        }
                    }
                    break;
            }
        }
    }

    private enum Wake { Ready, Idle, Ended }

    private static async Task<Wake> WaitAsync(FeedHub.Subscription subscription, TimeSpan keepAlive, CancellationToken ct)
    {
        using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tick.CancelAfter(keepAlive);
        try
        {
            return await subscription.Events.WaitToReadAsync(tick.Token) ? Wake.Ready : Wake.Ended;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Wake.Idle;
        }
    }

    private async Task<bool> MayFollowAsync(long userId, string? securityStamp, long adventureId, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(userId, ct);
        if (user is null || user.Status != UserStatus.Active || (securityStamp is not null && user.SecurityStamp != securityStamp))
        {
            return false;
        }
        return await adventures.RoleAsync(adventureId, userId, ct) is AdventureRole.Host or AdventureRole.Player;
    }
}
