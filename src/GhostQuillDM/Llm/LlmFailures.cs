namespace GhostQuillDM.Llm;

/// <summary>
/// Which failed LLM calls are worth one more try, and how long to wait first (ADR-0018). Shared by the DM's calls and condensing, so
/// the two never disagree about what a passing fault is.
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
