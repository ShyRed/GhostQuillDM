namespace GhostQuillDM.Turns;

/// <summary>Error codes of the player phase and DM turns (#9); the browser translates them (ADR-0009).</summary>
public static class PlayErrors
{
    /// <summary>The user has no character with a player in the adventure, so there is nobody to act for.</summary>
    public const string NoCharacter = "no_character";

    /// <summary>The action is empty, or only white space and invisible characters.</summary>
    public const string InvalidAction = "invalid_action";

    /// <summary>
    /// The action is longer than the safety cap (<c>actionMaxLength</c> of the server settings), counted in Unicode code points.
    /// </summary>
    public const string ActionTooLong = "action_too_long";

    /// <summary>The round's player phase is over: its DM turn has started (it is being written, or it failed).</summary>
    public const string DmTurnStarted = "dm_turn_started";

    /// <summary>The request named no round, or one that has not begun (or a number no round can have).</summary>
    public const string InvalidRound = "invalid_round";

    /// <summary>An admin's action cap lies outside the allowed range.</summary>
    public const string InvalidActionMaxLength = "invalid_action_max_length";
}

/// <summary>Where the adventure's newest round is (<see cref="RoundResponse.Phase"/>).</summary>
public static class Phases
{
    /// <summary>No round yet: the adventure is in Setup.</summary>
    public const string None = "none";

    /// <summary>The player phase: players submit and edit their actions.</summary>
    public const string Players = "players";

    /// <summary>The round's DM turn is being written.</summary>
    public const string Writing = "writing";

    /// <summary>The newest attempt at the round's DM turn failed; the host can start it again.</summary>
    public const string Failed = "failed";

    /// <summary>The round's DM turn is stored, and no round follows it.</summary>
    public const string Done = "done";

    /// <summary>The adventure is finished: nothing more happens. A round left in its player phase is never revealed.</summary>
    public const string Finished = "finished";
}

/// <summary>A player's action for a round (<c>PUT /api/adventures/{id}/action</c>): the round they write for, and the text.</summary>
public sealed record ActionRequest(long? Round, string? Text);

/// <summary>The host starts the DM turn of round <see cref="Round"/> now (<c>POST /api/adventures/{id}/turn</c>).</summary>
public sealed record ForceTurnRequest(long? Round);

/// <summary>A character of the round as everyone may see it: who has acted, never what (until the DM turn starts).</summary>
public sealed record PhaseCharacter(long? Id, string Name, string? Player, bool Acted);

/// <summary>The viewer's own action in the round.</summary>
public sealed record OwnAction(string Text, DateTimeOffset UpdatedAt);

/// <summary>
/// The adventure's newest round as one user sees it. <see cref="Characters"/> lists who acts in it: during the player phase the
/// characters with a player and whether they have acted; once the DM turn started, the round's actions as recorded (those
/// that did not act are holding back). Only the viewer's own action carries its text (<see cref="MyAction"/>); everyone sees the
/// others' once the DM turn starts, in the feed. <see cref="ActionMaxLength"/> is the safety cap in Unicode code points;
/// <see cref="ActionReadLimit"/>, during the player phase, about how many characters of an action the DM reads at least (a longer
/// one is cut in the prompt, never in the event log).
/// </summary>
public sealed record RoundResponse(
    long? RoundId,
    int? Round,
    string Phase,
    string? Error,
    List<PhaseCharacter> Characters,
    long? MyCharacterId,
    OwnAction? MyAction,
    int ActionMaxLength,
    int? ActionReadLimit = null);

/// <summary>
/// Payload of an <see cref="TurnEventTypes.ActionSubmitted"/> event: a character submitted its action for the round. No text:
/// the others see who has acted, not what, until the DM turn starts.
/// </summary>
public sealed record ActionSubmittedEvent(long RoundId, int Round, long CharacterId, string CharacterName, DateTimeOffset At);

/// <summary>One action of a round as revealed when its DM turn starts; <see cref="HoldingBack"/> when the character did not act.</summary>
public sealed record RevealedAction(long? CharacterId, string CharacterName, bool HoldingBack, string Text);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnStarted"/> event: the round's player phase is over and attempt
/// <see cref="Attempt"/> at its DM turn begins. It carries every action of the round, which everyone may now read.
/// <see cref="Forced"/> when the host started it before everyone had acted.
/// </summary>
public sealed record DmTurnStartedEvent(long RoundId, int Round, int Attempt, bool Forced, List<RevealedAction> Actions, DateTimeOffset At);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnFailed"/> event: an attempt at a round's DM turn failed with <see cref="Error"/>;
/// its streamed text is discarded (the event names its live key).
/// </summary>
public sealed record DmTurnFailedEvent(long RoundId, int Round, int Attempt, string Error, DateTimeOffset At);
