using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>Error codes of starting and running an adventure; the browser translates them (ADR-0009).</summary>
public static class TurnErrors
{
    /// <summary>The adventure has no provider, or it was deleted before the call was made (the job queue's own code, #90).</summary>
    public const string NoProvider = LlmErrors.NoProvider;
    public const string NoCharacters = "no_characters";
    public const string AttributesNeedUpdating = "attributes_need_updating";
    public const string NotActive = "not_active";
    public const string NotPaused = "not_paused";
    public const string NotStarted = "not_started";
    public const string BibleNotReady = "bible_not_ready";
    public const string InvalidBible = "invalid_bible";
    public const string BibleTooLong = "bible_too_long";

    // Why generating the bible or a DM turn failed, besides the codes of LlmClient (provider_error, http_error, connection_failed,
    // connection_lost, malformed_stream, timeout).
    /// <summary>The provider cannot be reached (LlmClient's own code for a failed connection).</summary>
    public const string ConnectionFailed = LlmErrors.ConnectionFailed;

    /// <summary>The call took too long: LlmClient's code for a provider that stalls, and ours for a call past its time cap.</summary>
    public const string Timeout = LlmErrors.Timeout;

    /// <summary>The provider's context cannot hold a usable DM turn prompt (checked before the call).</summary>
    public const string ContextTooSmall = "context_too_small";

    /// <summary>The model's reply had no text.</summary>
    public const string EmptyReply = "empty_reply";

    /// <summary>
    /// The model's reply had no text because it reached its token cap first (finish reason <c>length</c>): typically a reasoning model
    /// that spent <c>GhostQuill:DmMaxTokens</c> thinking. Not retried, as it would end the same way; only a
    /// campaign bible gets another call, with a larger cap (#87).
    /// </summary>
    public const string EmptyReplyCutOff = "empty_reply_cut_off";

    /// <summary>The server stopped while the work was under way (found at the next start).</summary>
    public const string Interrupted = "interrupted";

    /// <summary>The provider's stored API key cannot be decrypted any more.</summary>
    public const string ApiKeyUnreadable = "api_key_unreadable";

    /// <summary>Something unexpected went wrong on the server.</summary>
    public const string ServerError = "server_error";

    /// <summary>A "turn final" hook threw (ADR-0017); its exception's type is logged, never its message.</summary>
    public const string HookFailed = "hook_failed";

    /// <summary>A "turn final" job's background work did not report within <c>GhostQuill:TurnFinalLeaseTimeout</c> (ADR-0017).</summary>
    public const string LeaseExpired = "lease_expired";
}

/// <summary>The SSE event names of starting and running an adventure (ADR-0013).</summary>
public static class TurnEventTypes
{
    /// <summary>Persisted: the adventure changed state (<see cref="AdventureStateEvent"/>).</summary>
    public const string AdventureState = "adventure_state";

    /// <summary>Persisted: a finished DM turn (<see cref="DmTurnEvent"/>); it names its attempt's live text in live_key.</summary>
    public const string DmTurn = "dm_turn";

    /// <summary>Live-only: the text of a DM turn so far, for a stream that subscribes while it is written (<see cref="DmTurnLive"/>).</summary>
    public const string DmTurnSnapshot = "dm_turn_snapshot";

    /// <summary>Live-only: the next piece of a DM turn being written (<see cref="DmTurnLive"/>).</summary>
    public const string DmTurnDelta = "dm_turn_delta";

    /// <summary>Persisted: a character submitted its action for the round, without its text (<see cref="ActionSubmittedEvent"/>).</summary>
    public const string ActionSubmitted = "action_submitted";

    /// <summary>Persisted: a round's DM turn started, with the round's actions (<see cref="DmTurnStartedEvent"/>).</summary>
    public const string DmTurnStarted = "dm_turn_started";

    /// <summary>Persisted: an attempt at a round's DM turn failed (<see cref="DmTurnFailedEvent"/>); it names its live text in live_key.</summary>
    public const string DmTurnFailed = "dm_turn_failed";

    /// <summary>Persisted: the host asked for a new version of the latest DM turn, now being written (<see cref="DmTurnRegeneratingEvent"/>).</summary>
    public const string DmTurnRegenerating = "dm_turn_regenerating";

    /// <summary>Persisted: a round's DM turn became final, its edit window closed (<see cref="DmTurnFinalEvent"/>).</summary>
    public const string DmTurnFinal = "dm_turn_final";

    /// <summary>
    /// Persisted: an attempt at a DM turn failed with a transient error and the DM tries once more by itself (<see cref="DmTurnRetryingEvent"/>);
    /// it names the failed attempt's live text in live_key, which ends it, and the retry streams under its own.
    /// </summary>
    public const string DmTurnRetrying = "dm_turn_retrying";

    /// <summary>Persisted: the mechanics of a final DM turn changed character sheets (<see cref="MechanicsAppliedEvent"/>, #13).</summary>
    public const string MechanicsApplied = "mechanics_applied";

    /// <summary>Persisted: the host set or cleared the adventure's turn deadline (<see cref="TurnDeadlineEvent"/>, #12).</summary>
    public const string TurnDeadline = "turn_deadline";

    /// <summary>
    /// Persisted: a round's turn deadline passed while nobody had acted, so no DM turn started (<see cref="TurnDeadlinePassedEvent"/>, #12); the
    /// round's first action starts it.
    /// </summary>
    public const string TurnDeadlinePassed = "turn_deadline_passed";
}

/// <summary>How an attempt at a DM turn came about (<c>dm_turns.kind</c>, ADR-0017).</summary>
public static class AttemptKinds
{
    /// <summary>The first generation of the round's DM turn, or the host starting it again after a failed attempt.</summary>
    public const string Generated = "generated";

    /// <summary>A new version the host asked for during the edit window; it streams like any DM turn.</summary>
    public const string Regenerated = "regenerated";

    /// <summary>The host's own text, stored verbatim without an LLM call.</summary>
    public const string Edited = "edited";
}

/// <summary>Where starting an adventure failed: generating the campaign bible, or the opening narration (round 0).</summary>
public static class StartStages
{
    public const string Bible = "bible";
    public const string Opening = "opening";
}

/// <summary>Why the last start of an adventure failed: the stage and the error code.</summary>
public sealed record StartFailure(string Stage, string Error);

/// <summary>
/// Payload of an <see cref="TurnEventTypes.AdventureState"/> event. <see cref="Failure"/> is set when a failed start returned the
/// adventure to Setup.
/// </summary>
public sealed record AdventureStateEvent(string State, DateTimeOffset At, StartFailure? Failure = null);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurn"/> event: the finished text of one attempt at a round's DM turn, which is now the
/// round's DM turn. The browser shows it in place of whatever it showed or streamed for that round. <see cref="Kind"/> says how the
/// attempt came about (<see cref="AttemptKinds"/>): a regenerated or edited one replaces the version shown before.
/// <see cref="AutoRetry"/> when the attempt was the DM's automatic retry after a transient failure (#11).
/// </summary>
public sealed record DmTurnEvent(long RoundId, int Round, int Attempt, string Text, DateTimeOffset At, string Kind = AttemptKinds.Generated,
    bool AutoRetry = false);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnRetrying"/> event: attempt <see cref="FailedAttempt"/> at the round's DM turn failed with
/// <see cref="Error"/>, a transient error, and attempt <see cref="Attempt"/> now tries once more by itself (#11), of the same kind: a
/// regeneration when <see cref="Regeneration"/>, so the version shown stays the round's DM turn meanwhile. The failed attempt's streamed
/// text is discarded.
/// </summary>
public sealed record DmTurnRetryingEvent(long RoundId, int Round, int Attempt, int FailedAttempt, string Error, DateTimeOffset At, bool Regeneration = false);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnRegenerating"/> event: attempt <see cref="Attempt"/> at the round's DM turn is being
/// written as a new version of it; the version shown stays the round's DM turn unless the new one finishes.
/// </summary>
public sealed record DmTurnRegeneratingEvent(long RoundId, int Round, int Attempt, DateTimeOffset At);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnFinal"/> event: the round's DM turn, attempt <see cref="Attempt"/>, is final; its edit
/// window has closed and it can no longer be regenerated or edited.
/// </summary>
public sealed record DmTurnFinalEvent(long RoundId, int Round, int Attempt, DateTimeOffset At);

/// <summary>Payload of the live-only snapshot and delta events of a DM turn being written: the text so far, or the next piece.</summary>
public sealed record DmTurnLive(long RoundId, int Round, int Attempt, string Text);

/// <summary>
/// The campaign bible as the host sees it. <see cref="Status"/> is <c>none</c> before the first start, then <c>pending</c>,
/// <c>done</c> or <c>failed</c> (with <see cref="Error"/>).
/// </summary>
public sealed record BibleResponse(string Status, string Text, string? Error, DateTimeOffset? EditedAt);

public sealed record BibleUpdateRequest(string? Text);
