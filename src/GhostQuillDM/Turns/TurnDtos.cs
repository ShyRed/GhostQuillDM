namespace GhostQuillDM.Turns;

/// <summary>Error codes of starting and running an adventure; the browser translates them (ADR-0009).</summary>
public static class TurnErrors
{
    public const string NoProvider = "no_provider";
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
    public const string ConnectionFailed = "connection_failed";

    /// <summary>The call took too long: LlmClient's code for a provider that stalls, and ours for a call past its time cap.</summary>
    public const string Timeout = "timeout";

    /// <summary>The provider's context cannot hold a usable DM turn prompt (checked before the call).</summary>
    public const string ContextTooSmall = "context_too_small";

    /// <summary>The model's reply had no text.</summary>
    public const string EmptyReply = "empty_reply";

    /// <summary>The server stopped while the work was under way (found at the next start).</summary>
    public const string Interrupted = "interrupted";

    /// <summary>The provider's stored API key cannot be decrypted any more.</summary>
    public const string ApiKeyUnreadable = "api_key_unreadable";

    /// <summary>Something unexpected went wrong on the server.</summary>
    public const string ServerError = "server_error";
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
/// Payload of a <see cref="TurnEventTypes.DmTurn"/> event: the finished text of one attempt at a round's DM turn. The browser shows
/// it in place of whatever it streamed for that round.
/// </summary>
public sealed record DmTurnEvent(long RoundId, int Round, int Attempt, string Text, DateTimeOffset At);

/// <summary>Payload of the live-only snapshot and delta events of a DM turn being written: the text so far, or the next piece.</summary>
public sealed record DmTurnLive(long RoundId, int Round, int Attempt, string Text);

/// <summary>
/// The campaign bible as the host sees it. <see cref="Status"/> is <c>none</c> before the first start, then <c>pending</c>,
/// <c>done</c> or <c>failed</c> (with <see cref="Error"/>).
/// </summary>
public sealed record BibleResponse(string Status, string Text, string? Error, DateTimeOffset? EditedAt);

public sealed record BibleUpdateRequest(string? Text);
