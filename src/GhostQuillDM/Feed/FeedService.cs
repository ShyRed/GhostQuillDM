using System.Globalization;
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
    public const string TooManyStreams = "too_many_streams";

    /// <summary>A story slice was asked for with parameters that do not go together, or for too many rounds.</summary>
    public const string InvalidRequest = "invalid_request";
}

/// <summary>
/// An opened adventure stream. <see cref="Slot"/> counts toward the user's stream limit: it is released when the stream ends, and
/// the caller disposes it when the request ends as well, in case the stream was never read.
/// </summary>
public sealed record FeedFollow(IAsyncEnumerable<FeedEvent> Events, IDisposable Slot);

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

    private readonly Lock _slotsLock = new();
    private readonly Dictionary<long, int> _openStreams = [];

    /// <summary>Posts an OOC message as a command of the adventure; it reaches every open stream of the adventure.</summary>
    public async Task<Outcome<FeedEvent>> PostOocAsync(long userId, long adventureId, string? text, CancellationToken ct = default)
    {
        var message = OocText.Clean(text);
        if (!OocText.HasVisibleText(message))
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
    /// Opens the adventure's stream (ADR-0013):
    /// <list type="number">
    /// <item>a snapshot of every live text in progress is queued, then the persisted events after <paramref name="afterId"/> (0 for
    /// all) are replayed from the database; a cursor beyond every id this database handed out replays everything after a
    /// <see cref="FeedEvent.Reset"/>;</item>
    /// <item>then new events follow as they happen, persisted ones exactly once and in id order. A live text whose finished event
    /// was already replayed is skipped.</item>
    /// </list>
    /// Every keep-alive interval, however busy the adventure is, the stream checks that the session
    /// (<paramref name="securityStamp"/>) is still valid and the user still the host or a player, and ends if not; it sends
    /// <see cref="FeedEvent.KeepAlive"/> if nothing else went out in that interval. A player who leaves or is kicked has their streams ended at
    /// once (<see cref="FeedHub.CloseUser"/>), without waiting for that check.
    /// A user may hold at most <c>GhostQuill:MaxStreamsPerUser</c> streams at once (TooMany beyond that).
    /// </summary>
    public async Task<Outcome<FeedFollow>> FollowAsync(long userId, string? securityStamp, long adventureId, long afterId,
        CancellationToken ct = default)
    {
        if (!await MayFollowAsync(userId, securityStamp, adventureId, ct))
        {
            return Outcome<FeedFollow>.NotFound();
        }
        if (TryTakeSlot(userId) is not { } slot)
        {
            return Outcome<FeedFollow>.Fail(Failure.TooMany, FeedErrors.TooManyStreams);
        }
        return Outcome<FeedFollow>.Ok(new FeedFollow(Stream(userId, securityStamp, adventureId, afterId, slot, ct), slot));
    }

    private async IAsyncEnumerable<FeedEvent> Stream(long userId, string? securityStamp, long adventureId, long afterId, Slot slot,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The slot is released when the stream ends, and again (without effect) when the request ends, in case it never started.
        using var ownSlot = slot;
        // Subscribe before reading the database: an event committed meanwhile shows up in both and is skipped the second time.
        using var subscription = hub.Subscribe(adventureId, userId);
        // Check again now that the subscription exists: a delete that ran in between closed the adventure's streams without it.
        if (!await MayFollowAsync(userId, securityStamp, adventureId, ct))
        {
            yield break;
        }
        // Something to send at once, so the response starts (EventSource reports "open") even when there is nothing to replay.
        yield return FeedEvent.KeepAlive;

        var last = afterId;
        if (afterId > await store.NewestIdAsync(ct))
        {
            yield return FeedEvent.Reset;
            last = 0;
        }
        // Live texts whose finished event has been sent: their snapshot and deltas are stale.
        var finished = new HashSet<string>(StringComparer.Ordinal);
        List<FeedEvent> page;
        do
        {
            page = await store.ReadAfterAsync(adventureId, last, ct);
            foreach (var replayed in page)
            {
                // The user lost their access meanwhile (#14): nothing committed after that may reach them, not even from the database.
                if (subscription.Closed)
                {
                    yield break;
                }
                if (replayed.LiveKey is { } key)
                {
                    finished.Add(key);
                }
                yield return replayed;
                last = replayed.Id;
            }
        }
        while (page.Count == FeedStore.PageSize);

        var keepAlive = options.Value.FeedKeepAlive;
        var nextCheck = clock.GetUtcNow() + keepAlive;
        var sentSinceCheck = false;
        while (await WaitAsync(subscription, nextCheck - clock.GetUtcNow(), ct))
        {
            // On a fixed schedule, not only when the stream is idle: a busy adventure would otherwise never be re-checked.
            if (clock.GetUtcNow() >= nextCheck)
            {
                if (!await MayFollowAsync(userId, securityStamp, adventureId, ct))
                {
                    yield break;
                }
                if (!sentSinceCheck)
                {
                    yield return FeedEvent.KeepAlive;
                }
                sentSinceCheck = false;
                nextCheck = clock.GetUtcNow() + keepAlive;
            }
            while (subscription.TryRead(out var next))
            {
                if (next.IsLive)
                {
                    if (next.LiveKey is { } key && finished.Contains(key))
                    {
                        continue;
                    }
                }
                else
                {
                    if (next.Id <= last)
                    {
                        continue;
                    }
                    last = next.Id;
                    if (next.LiveKey is { } key)
                    {
                        finished.Add(key);
                    }
                }
                // Also here: a client that reads about as fast as events arrive keeps this loop from ever running dry.
                if (clock.GetUtcNow() >= nextCheck)
                {
                    if (!await MayFollowAsync(userId, securityStamp, adventureId, ct))
                    {
                        yield break;
                    }
                    nextCheck = clock.GetUtcNow() + keepAlive;
                }
                yield return next;
                sentSinceCheck = true;
            }
        }
    }

    /// <summary>Waits until an event is ready or <paramref name="timeout"/> passes; false once the hub has ended the stream.</summary>
    private static async Task<bool> WaitAsync(FeedHub.Subscription subscription, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return true;
        }
        using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tick.CancelAfter(timeout);
        try
        {
            return await subscription.WaitToReadAsync(tick.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return true;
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

    private Slot? TryTakeSlot(long userId)
    {
        lock (_slotsLock)
        {
            var open = _openStreams.GetValueOrDefault(userId);
            if (open >= options.Value.MaxStreamsPerUser)
            {
                return null;
            }
            _openStreams[userId] = open + 1;
            return new Slot(this, userId);
        }
    }

    private void ReleaseSlot(long userId)
    {
        lock (_slotsLock)
        {
            if (_openStreams.TryGetValue(userId, out var open) && open > 1)
            {
                _openStreams[userId] = open - 1;
            }
            else
            {
                _openStreams.Remove(userId);
            }
        }
    }

    /// <summary>One of a user's open streams; disposing it more than once releases it once.</summary>
    private sealed class Slot(FeedService owner, long userId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseSlot(userId);
            }
        }
    }
}

/// <summary>Cleaning OOC message text (docs/spec.md §5).</summary>
internal static class OocText
{
    /// <summary>
    /// Trims the text and removes bidirectional embedding, override and isolate controls (U+202A–U+202E, U+2066–U+2069), which
    /// could make one player's message display reversed or bleed into the next one.
    /// </summary>
    public static string Clean(string? text) =>
        string.Concat((text ?? "").Where(c => c is not ((>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')))).Trim();

    /// <summary>False for text made only of white space and invisible format characters (e.g. zero-width spaces).</summary>
    public static bool HasVisibleText(string text) =>
        text.Any(c => !char.IsWhiteSpace(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format);
}
