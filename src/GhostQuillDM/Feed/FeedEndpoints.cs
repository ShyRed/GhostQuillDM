using System.Globalization;
using System.Net.ServerSentEvents;
using System.Security.Claims;
using System.Threading.RateLimiting;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;

namespace GhostQuillDM.Feed;

public sealed record OocMessageRequest(string? Text);

public sealed record OocPostResponse(long EventId);

/// <summary>
/// What a page tells of its reader (<see cref="ReadingReport"/>): the round they have read (<see cref="Round"/>, the <see cref="Attempt"/> of its DM turn,
/// and <see cref="From"/>, from which round on that page had them all), how far they have caught up on their gap, and up to where they have given unread rounds up.
/// </summary>
public sealed record ReadRequest(int? Round, int? Attempt, int? From, int? CaughtUp, int? Dismissed);

public static class FeedEndpoints
{
    /// <summary>Rate limit for OOC messages, per signed-in user.</summary>
    public const string OocRateLimit = "ooc";

    /// <summary>How soon a browser reconnects after the server ended its stream (sent as the SSE retry field).</summary>
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(2);

    public static void AddOocRateLimit(this RateLimiterOptions options, int messagesPerMinute) =>
        options.AddPolicy(OocRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
            AccountService.UserId(context.User)?.ToString(CultureInfo.InvariantCulture) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = messagesPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public static void MapFeedEndpoints(this IEndpointRouteBuilder app)
    {
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapGet("/{id:long}/events", Events);
        adventures.MapPost("/{id:long}/ooc", PostOoc).RequireRateLimiting(OocRateLimit);
        adventures.MapGet("/{id:long}/ooc", OlderOoc);
        adventures.MapGet("/{id:long}/story", Story);
        adventures.MapPut("/{id:long}/read", MarkRead);
    }

    /// <summary>
    /// The adventure's SSE stream (ADR-0008, ADR-0013). Replay starts after the Last-Event-ID header, which EventSource sends when
    /// it reconnects; a client opening a new EventSource passes its last id as <c>?after=</c> instead. The header wins.
    /// </summary>
    private static async Task<Results<ServerSentEventsResult<string>, JsonHttpResult<ApiError>>> Events(
        long id, string? after, HttpContext http, FeedService feed, CancellationToken ct)
    {
        var header = http.Request.Headers["Last-Event-ID"].ToString();
        if (!TryCursor(header.Length > 0 ? header : after, out var cursor))
        {
            return Problem(Outcome<bool>.Fail(Failure.Invalid, FeedErrors.InvalidEventId));
        }
        var outcome = await feed.FollowAsync(UserId(http), http.User.FindFirstValue(AccountService.StampClaim), id, cursor, ct);
        if (outcome.Value is not { } follow)
        {
            return Problem(outcome);
        }
        // Frees the user's stream slot when the request ends, however it ends.
        http.Response.RegisterForDispose(follow.Slot);
        return TypedResults.ServerSentEvents(follow.Events.Select(ToSse));
    }

    private static async Task<Results<Created<OocPostResponse>, JsonHttpResult<ApiError>>> PostOoc(
        long id, OocMessageRequest request, HttpContext http, FeedService feed, CancellationToken ct)
    {
        var outcome = await feed.PostOocAsync(UserId(http), id, request.Text, ct);
        return outcome.Value is { } posted ? TypedResults.Created((string?)null, new OocPostResponse(posted.Id)) : Problem(outcome);
    }

    /// <summary>
    /// A slice of the story (ADR-0032): <c>?last=3</c>, also with <c>&amp;unread=10</c>, <c>?before={round}&amp;count=10</c> (count is 10 without it) or <c>?chapterOf={round}</c>. Any
    /// other combination, a value that is no number, or a number of rounds outside 1 to <see cref="StorySlices.MaxRounds"/>, is an
    /// <c>invalid_request</c>. They come as text, so that one that cannot be read gets that answer too.
    /// </summary>
    private static async Task<Results<Ok<StorySlice>, JsonHttpResult<ApiError>>> Story(
        long id, string? last, string? unread, string? before, string? count, string? chapterOf, HttpContext http, StoryStore story, CancellationToken ct)
    {
        StoryRange? range = (last, unread, before, count, chapterOf) switch
        {
            ({ } text, null, null, null, null) when TryRounds(text, out var rounds) => new StoryRange.Last(rounds),
            ({ } text, { } more, null, null, null) when TryRounds(text, out var rounds) && TryRounds(more, out var most) => new StoryRange.Last(rounds, most),
            (null, null, { } text, null, null) when TryNumber(text, out var round) => new StoryRange.Before(round, StorySlices.MaxRounds),
            (null, null, { } text, { } many, null) when TryNumber(text, out var round) && TryRounds(many, out var rounds) => new StoryRange.Before(round, rounds),
            (null, null, null, null, { } text) when TryNumber(text, out var round) => new StoryRange.ChapterOf(round),
            _ => null,
        };
        if (range is null)
        {
            return Problem(Outcome<StorySlice>.Fail(Failure.Invalid, FeedErrors.InvalidRequest));
        }
        var outcome = await story.SliceAsync(UserId(http), id, range, ct);
        return outcome.Value is { } slice ? TypedResults.Ok(slice) : Problem(outcome);

        static bool TryNumber(string text, out int number) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
        static bool TryRounds(string text, out int rounds) => TryNumber(text, out rounds) && rounds is >= 1 and <= StorySlices.MaxRounds;
    }

    /// <summary>
    /// What the user has read (#146). Answers with their position as it is now; a report about something before it changes nothing.
    /// </summary>
    private static async Task<Results<Ok<ReadingPosition>, JsonHttpResult<ApiError>>> MarkRead(
        long id, ReadRequest request, HttpContext http, ReadingPositionStore positions, CancellationToken ct)
    {
        (int, int, int)? read = request is { Round: >= 0 and var round, Attempt: >= 1 and var attempt, From: >= 0 and var from } && from <= round
            ? (round, attempt, from) : null;
        var isWhole = read is not null || request is { Round: null, Attempt: null, From: null } and not { CaughtUp: null, Dismissed: null };
        if (!isWhole || request.CaughtUp < 0 || request.Dismissed < 0)
        {
            return Problem(Outcome<ReadingPosition>.Fail(Failure.Invalid, FeedErrors.InvalidRequest));
        }
        var outcome = await positions.MoveAsync(UserId(http), id, new ReadingReport(read, request.CaughtUp, request.Dismissed), ct);
        return outcome.Value is { } position ? TypedResults.Ok(position) : Problem(outcome);
    }

    /// <summary>The <see cref="StorySlices.OocMessages"/> OOC messages before event <paramref name="before"/>, for paging back from a slice's.</summary>
    private static async Task<Results<Ok<OocPage>, JsonHttpResult<ApiError>>> OlderOoc(
        long id, string? before, HttpContext http, StoryStore story, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(before) || !TryCursor(before, out var eventId))
        {
            return Problem(Outcome<OocPage>.Fail(Failure.Invalid, FeedErrors.InvalidEventId));
        }
        var outcome = await story.OocAsync(UserId(http), id, eventId, ct);
        return outcome.Value is { } page ? TypedResults.Ok(page) : Problem(outcome);
    }

    private static SseItem<string> ToSse(FeedEvent e) => new(e.Data, e.Type)
    {
        EventId = e.IsLive ? null : e.Id.ToString(CultureInfo.InvariantCulture),
        ReconnectionInterval = ReferenceEquals(e, FeedEvent.KeepAlive) ? Reconnect : null,
    };

    private static bool TryCursor(string? value, out long cursor)
    {
        cursor = 0;
        return string.IsNullOrEmpty(value)
            || (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out cursor) && cursor >= 0);
    }

    private static JsonHttpResult<ApiError> Problem<T>(Outcome<T> outcome) => AdventureEndpoints.Problem(outcome);

    // The Active policy guarantees a signed-in user with an id claim.
    private static long UserId(HttpContext http) => AccountService.UserId(http.User)!.Value;
}
