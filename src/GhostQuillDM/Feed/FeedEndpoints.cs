using System.Globalization;
using System.Net.ServerSentEvents;
using System.Security.Claims;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Feed;

public sealed record OocMessageRequest(string? Text);

public sealed record OocPostResponse(long EventId);

public static class FeedEndpoints
{
    public static void MapFeedEndpoints(this IEndpointRouteBuilder app)
    {
        var adventures = app.MapGroup("/api/adventures").RequireAuthorization(Policies.Active);
        adventures.MapGet("/{id:long}/events", Events);
        adventures.MapPost("/{id:long}/ooc", PostOoc);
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
        if (outcome.Value is not { } events)
        {
            return Problem(outcome);
        }
        return TypedResults.ServerSentEvents(events.Select(ToSse));
    }

    private static async Task<Results<Created<OocPostResponse>, JsonHttpResult<ApiError>>> PostOoc(
        long id, OocMessageRequest request, HttpContext http, FeedService feed, CancellationToken ct)
    {
        var outcome = await feed.PostOocAsync(UserId(http), id, request.Text, ct);
        return outcome.Value is { } posted ? TypedResults.Created((string?)null, new OocPostResponse(posted.Id)) : Problem(outcome);
    }

    private static SseItem<string> ToSse(FeedEvent e) =>
        new(e.Data, e.Type) { EventId = e.Id > 0 ? e.Id.ToString(CultureInfo.InvariantCulture) : null };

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
