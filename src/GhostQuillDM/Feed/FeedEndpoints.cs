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
