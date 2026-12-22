using System.Net.Sockets;

namespace GhostQuillDM.Llm;

/// <summary>
/// What a failed LLM call means to the code around it. Which failures are worth one more try, and how long to wait first (ADR-0018), shared by the
/// DM's calls and condensing, so the two never disagree about what a passing fault is. And why a connection failed or a wait ran out
/// (<see cref="KindOf"/>, #65), for the gateway's log line and the call log, and whether the gateway has logged it (<see cref="LoggedByGateway"/>), for
/// every caller that logs its failed calls.
/// </summary>
public static class LlmFailures
{
    /// <summary>The longest a provider's <c>Retry-After</c> is honoured; a longer wait would keep the table waiting for nothing.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>The 429 of a provider account that has run out of credit, which waiting does not fix.</summary>
    public const string InsufficientQuota = "insufficient_quota";

    /// <summary>
    /// Whether a failed call is a passing fault worth one more try: a stall (the idle timeout, not the whole-call cap, so the worst case
    /// stays one call timeout), a broken stream, an unreadable stream, an error the provider reported inside its stream, or HTTP 5xx, 408
    /// or 429 (unless the account is out of quota). Other HTTP 4xx fail the same way again. A failed connection
    /// (<see cref="HttpRequestException"/>) is transient too; callers handle it apart, as it is no <see cref="LlmException"/>.
    /// </summary>
    public static bool IsTransient(LlmException failure) => failure.Code switch
    {
        LlmErrors.Timeout => failure.Stalled,
        LlmErrors.ConnectionLost or LlmErrors.MalformedStream or LlmErrors.ProviderError => true,
        LlmErrors.HttpError => failure.Status switch
        {
            429 => !string.Equals(failure.ProviderCode, InsufficientQuota, StringComparison.Ordinal),
            408 => true,
            >= 500 => true,
            _ => false,
        },
        _ => false,
    };

    /// <summary>
    /// Why the connection of a failed call did not come about or did not last, or which wait ran out (#65): the <see cref="LlmFailureKind"/>
    /// of a <c>timeout</c> or of a stream that ended early; for <c>connection_failed</c> and every other <c>connection_lost</c> the
    /// <see cref="HttpRequestError"/> and the <see cref="SocketError"/>, whichever there are (<c>Unknown</c> when .NET says neither). Null for every
    /// other failure. Names of enums only, so it may go to the server log.
    /// </summary>
    public static string? KindOf(Exception failure) => failure switch
    {
        LlmException { Kind: { } kind } => kind.ToString(),
        LlmException { InnerException: IOException broken } => Names((broken as HttpIOException)?.HttpRequestError, broken),
        HttpRequestException failed => Names(failed.HttpRequestError, failed),
        _ => null,
    };

    /// <summary>
    /// Whether <see cref="LlmGateway"/> has logged this failure of a call, with its kind: a failed or lost connection, or a timeout. The gateway and
    /// the callers both ask here, so each failure is logged by exactly one of them. A caller may still log what follows from it (a retry, a
    /// back-off, a retrieval without embeddings).
    /// </summary>
    public static bool LoggedByGateway(Exception failure) => KindOf(failure) is not null;

    /// <summary>The error's name and that of the socket error under it, comma-separated.</summary>
    private static string Names(HttpRequestError? error, Exception failure)
    {
        var inner = failure.InnerException;
        while (inner is not (null or SocketException))
        {
            inner = inner.InnerException;
        }
        string?[] names = [error?.ToString(), (inner as SocketException)?.SocketErrorCode.ToString()];
        var known = string.Join(", ", names.OfType<string>());
        return known.Length > 0 ? known : nameof(HttpRequestError.Unknown);
    }

    /// <summary>
    /// How long to wait before retrying <paramref name="failure"/>: for HTTP 429 and 503 (a busy or loading provider) its
    /// <c>Retry-After</c>, at most <see cref="MaxRetryAfter"/>, or <paramref name="fallback"/> without one; nothing for the others.
    /// </summary>
    public static TimeSpan RetryDelay(LlmException failure, TimeSpan fallback)
    {
        if (failure is not { Code: LlmErrors.HttpError, Status: 429 or 503 })
        {
            return TimeSpan.Zero;
        }
        return TimeSpan.FromTicks(Math.Clamp((failure.RetryAfter ?? fallback).Ticks, 0, MaxRetryAfter.Ticks));
    }
}
