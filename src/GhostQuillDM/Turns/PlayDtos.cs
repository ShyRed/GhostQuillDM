using System.Text.Json.Serialization;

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

    /// <summary>
    /// The condensed version the author wrote is longer than the DM reads of an action; the error carries that limit
    /// (<see cref="ApiError.Limit"/>).
    /// </summary>
    public const string CondensedTooLong = "condensed_too_long";

    /// <summary>The author has no action in the round that has a condensed version (it is short enough to be read whole).</summary>
    public const string ActionNotCondensed = "action_not_condensed";

    /// <summary>The round's DM turn has not started yet, so its actions and their condensed versions are still private.</summary>
    public const string DmTurnNotStarted = "dm_turn_not_started";

    /// <summary>Condensing failed: the utility model's version was more than a fifth longer than the DM reads of an action.</summary>
    public const string CondensedReplyTooLong = "condensed_reply_too_long";

    /// <summary>Condensing failed: the utility model's reply was cut off by its token cap (a reasoning model may spend it on thinking).</summary>
    public const string CondensedReplyCutOff = "condensed_reply_cut_off";

    /// <summary>Condensing failed: the action needs more parts than allowed to be condensed on the provider's context.</summary>
    public const string ActionTooLongToCondense = "action_too_long_to_condense";

    /// <summary>The DM turn's edit window has closed (the next round's first action arrived, or the adventure finished): it is final.</summary>
    public const string DmTurnFinal = "dm_turn_final";

    /// <summary>
    /// The latest DM turn is being regenerated: until the new version is written, it cannot be regenerated or edited again, and the next
    /// round takes no action and no forced DM turn (they would close its edit window).
    /// </summary>
    public const string DmTurnRegenerating = "dm_turn_regenerating";

    /// <summary>
    /// The host's edit was made from a version of the DM turn that is no longer the round's DM turn (a regeneration or another edit came
    /// in between).
    /// </summary>
    public const string DmTurnChanged = "dm_turn_changed";

    /// <summary>The host's edit named no attempt (or one no attempt can have), so it cannot say which version it was made from.</summary>
    public const string InvalidAttempt = "invalid_attempt";

    /// <summary>The host's text for a DM turn is empty, or only white space and invisible characters.</summary>
    public const string InvalidDmTurn = "invalid_dm_turn";

    /// <summary>The host's text for a DM turn is longer than <see cref="PlayService.DmTurnMax"/> code points.</summary>
    public const string DmTurnTooLong = "dm_turn_too_long";

    /// <summary>The user's character died in a deadly adventure (#13): it can no longer act, and holds back for the rest of the adventure.</summary>
    public const string CharacterDead = "character_dead";

    /// <summary>The user's character is Down (0 HP in a heroic adventure, #13): it cannot act or roll until it is healed, and holds back meanwhile.</summary>
    public const string CharacterDown = "character_down";

    /// <summary>The roll names no check request of the turn before that asks the user's character to roll in this round.</summary>
    public const string NoCheck = "no_check";

    /// <summary>The user's character has rolled for this check request already: a check is rolled once.</summary>
    public const string AlreadyRolled = "already_rolled";
}

/// <summary>What the DM read of an action when it wrote an attempt (<c>dm_turn_reads.reading</c>, #23's reading rule).</summary>
public static class ActionReadings
{
    /// <summary>The whole action.</summary>
    public const string Full = "full";

    /// <summary>The start of the action, cut with the marker: it had no condensed version, or the round left no room for it.</summary>
    public const string FullCut = "full_cut";

    /// <summary>The whole condensed version.</summary>
    public const string Condensed = "condensed";

    /// <summary>The start of the condensed version, cut with the marker.</summary>
    public const string CondensedCut = "condensed_cut";
}

/// <summary>What the DM read of one action (<see cref="ActionReadings"/>) in the prompt of an attempt.</summary>
public sealed record ActionRead(long ActionId, string Reading);

/// <summary>Where an action's condensed version is (<see cref="CondensedAction.State"/>, ADR-0016).</summary>
public static class CondensedStates
{
    /// <summary>The action is short enough to be read whole (or it is holding back): there is no condensed version.</summary>
    public const string None = "none";

    /// <summary>A condense job is running on the utility model.</summary>
    public const string Pending = "pending";

    /// <summary>The utility model condensed the action; the DM reads this version.</summary>
    public const string Done = "done";

    /// <summary>Condensing failed; the DM reads the start of the full text, cut with the marker.</summary>
    public const string Failed = "failed";

    /// <summary>The author wrote the condensed version themselves; the DM reads it and it is never condensed again.</summary>
    public const string Author = "author";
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

    /// <summary>
    /// The round's player phase waits: the DM turn before it is being regenerated (#10). Actions and forcing the turn are refused until
    /// the new version is written or fails.
    /// </summary>
    public const string Regenerating = "regenerating";
}

/// <summary>A player's action for a round (<c>PUT /api/adventures/{id}/action</c>): the round they write for, and the text.</summary>
public sealed record ActionRequest(long? Round, string? Text);

/// <summary>
/// The author's own condensed version of their action for round <see cref="Round"/>
/// (<c>PUT /api/adventures/{id}/action/condensed</c>).
/// </summary>
public sealed record CondensedRequest(long? Round, string? Text);

/// <summary>The host starts the DM turn of round <see cref="Round"/> now (<c>POST /api/adventures/{id}/turn</c>).</summary>
public sealed record ForceTurnRequest(long? Round);

/// <summary>The host regenerates the latest DM turn, of round <see cref="Round"/> (<c>POST /api/adventures/{id}/turn/regenerate</c>).</summary>
public sealed record RegenerateRequest(long? Round);

/// <summary>
/// The host replaces the text of the latest DM turn, of round <see cref="Round"/> (<c>PUT /api/adventures/{id}/turn</c>), with an edit of
/// attempt <see cref="Attempt"/>, the version the host started from.
/// </summary>
public sealed record TurnEditRequest(long? Round, long? Attempt, string? Text);

/// <summary>
/// The latest DM turn while it is in its edit window: its round, the attempt that is the round's DM turn now and how that came about
/// (<see cref="AttemptKinds"/>). Null in <see cref="RoundResponse.EditWindow"/> once the turn is final. For the host only:
/// <see cref="Mechanics"/>, the turn's mechanical tags as tag lines (what applies once it is final, ADR-0019), and
/// <see cref="MechanicsError"/> when the turn held tags no one could read, and <see cref="Unresolved"/>, the tag lines that name no character
/// with a player (they apply to nobody).
/// </summary>
public sealed record EditWindowView(int Round, int Attempt, string Kind, string? Mechanics = null, string? MechanicsError = null,
    string? Unresolved = null);

/// <summary>
/// A character of the round as everyone may see it: who has acted, never what (until the DM turn starts); <see cref="Dead"/> once it died in
/// a deadly adventure, <see cref="Down"/> while it is at 0 HP in a heroic one (#13): it holds back and is not waited for.
/// </summary>
public sealed record PhaseCharacter(long? Id, string Name, string? Player, bool Acted, bool Dead = false, bool Down = false);

/// <summary>
/// An action's condensed version as its author sees it: its <see cref="State"/> (<see cref="CondensedStates"/>), the
/// <see cref="Text"/> the DM will read (done or author-written), or the <see cref="Error"/> code condensing failed with.
/// </summary>
public sealed record CondensedAction(string State, string? Text, string? Error);

/// <summary>The viewer's own action in the round, with its condensed version if it has one (null: short enough to be read whole).</summary>
public sealed record OwnAction(string Text, DateTimeOffset UpdatedAt, CondensedAction? Condensed = null);

/// <summary>
/// The adventure's newest round as one user sees it. <see cref="Characters"/> lists who acts in it: during the player phase the
/// characters with a player and whether they have acted; once the DM turn started, the round's actions as recorded (those
/// that did not act are holding back). Only the viewer's own action carries its text (<see cref="MyAction"/>); everyone sees the
/// others' once the DM turn starts, in the feed. <see cref="ActionMaxLength"/> is the safety cap in Unicode code points;
/// <see cref="ActionReadLimit"/>, during the player phase, about how many characters of an action the DM reads at least (a longer
/// one is cut in the prompt, never in the event log). <see cref="EditWindow"/> is the latest DM turn while the host may still
/// regenerate or edit it. <see cref="MyCharacterDead"/>: the viewer's character died (deadly, #13) and can no longer act;
/// <see cref="MyCharacterDown"/>: it is Down (heroic, 0 HP) and cannot act until it is healed.
/// <see cref="MyChecks"/>: the check requests of the turn before that ask the viewer's character to roll in this round, with the server's roll
/// once made; the viewer's own, until the DM turn starts reveals every roll. <see cref="Deadline"/>: the round's turn deadline (#12) while its
/// player phase lasts and the adventure has one.
/// </summary>
/// <summary>
/// The host's early warning (#19, <c>GET /api/adventures/{id}/dm-context</c>): the smallest context size with a usable DM prompt for the adventure
/// as it is, its provider's context size (null without a provider), and the read limit on it (<see cref="ReadLimit"/>, per action, for the
/// characters it has now). <see cref="TooSmall"/> when every DM turn would fail with <c>context_too_small</c>; <see cref="Cramped"/> when the DM
/// would read less than <see cref="ComfortableReadLimit"/> characters of each action (German tables of three or four at 8k): 16k is recommended.
/// </summary>
public sealed record DmContextCheck(int Minimum, int? ContextSize, int ReadLimit = 0)
{
    /// <summary>The least read limit worth playing with: below it nearly every action is condensed to a few sentences.</summary>
    public const int ComfortableReadLimit = 500;

    public bool TooSmall => ContextSize < Minimum;

    public bool Cramped => !TooSmall && ContextSize is not null && ReadLimit < ComfortableReadLimit;
}

public sealed record RoundResponse(
    long? RoundId,
    int? Round,
    string Phase,
    string? Error,
    List<PhaseCharacter> Characters,
    long? MyCharacterId,
    OwnAction? MyAction,
    int ActionMaxLength,
    int? ActionReadLimit = null,
    EditWindowView? EditWindow = null,
    bool MyCharacterDead = false,
    List<CheckView>? MyChecks = null,
    bool MyCharacterDown = false,
    TurnDeadlineView? Deadline = null);

/// <summary>
/// Payload of an <see cref="TurnEventTypes.ActionSubmitted"/> event: a character submitted its action for the round. No text:
/// the others see who has acted, not what, until the DM turn starts.
/// </summary>
public sealed record ActionSubmittedEvent(long RoundId, int Round, long CharacterId, string CharacterName, DateTimeOffset At);

/// <summary>
/// One action of a round as revealed when its DM turn starts; <see cref="HoldingBack"/> when the character did not act.
/// <see cref="Condensed"/> when the action was long enough to have a condensed version (or an attempt at one), which everyone may
/// open once the turn has started (<c>GET …/rounds/{round}/condensed</c>); the feed carries the full text only.
/// </summary>
public sealed record RevealedAction(long? CharacterId, string CharacterName, bool HoldingBack, string Text, bool Condensed = false)
{
    /// <summary>The action's row, to record what the DM read of it; never part of a feed payload.</summary>
    [JsonIgnore]
    public long? ActionId { get; init; }

    /// <summary>The condensed text the DM reads in place of <see cref="Text"/> (done or author-written); never part of a feed payload.</summary>
    [JsonIgnore]
    public string? CondensedText { get; init; }

    /// <summary>The condensed text was written by the action's author; never part of a feed payload.</summary>
    [JsonIgnore]
    public bool CondensedByAuthor { get; init; }

    /// <summary>A condense job for the action is still running; never part of a feed payload.</summary>
    [JsonIgnore]
    public bool CondensePending { get; init; }
}

/// <summary>
/// One action's condensed version as everyone may open it once the round's DM turn has started. <see cref="Read"/> is what the DM read
/// of the action (<see cref="ActionReadings"/>) when it wrote the round's DM turn (the newest version it wrote); null before that, or
/// for turns written before it was recorded.
/// </summary>
public sealed record CondensedActionView(long? CharacterId, string CharacterName, string State, string? Text, string? Error, string? Read = null);

/// <summary>
/// The condensed versions of a round's actions (<c>GET /api/adventures/{id}/rounds/{round}/condensed</c>): what the DM read in
/// place of the long ones. Only actions that have or had one are listed.
/// </summary>
public sealed record CondensedRoundResponse(int Round, List<CondensedActionView> Actions);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnStarted"/> event: the round's player phase is over and attempt
/// <see cref="Attempt"/> at its DM turn begins. It carries every action of the round, which everyone may now read.
/// <see cref="Forced"/> when it started before everyone had acted: the host forced it, or its turn deadline passed (#12), which
/// <see cref="Deadline"/> says. <see cref="Checks"/>: the round's check requests with the server's rolls (#13), which everyone may now see
/// too; none (null) when the turn before asked for no check.
/// </summary>
public sealed record DmTurnStartedEvent(long RoundId, int Round, int Attempt, bool Forced, List<RevealedAction> Actions, DateTimeOffset At,
    List<RevealedCheck>? Checks = null, bool Deadline = false);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.DmTurnFailed"/> event: an attempt at a round's DM turn failed with <see cref="Error"/>;
/// its streamed text is discarded (the event names its live key). <see cref="Regeneration"/> when it was a regeneration: the version
/// shown before stays the round's DM turn, and the round goes on. <see cref="AutoRetry"/> when the failed attempt was the DM's automatic
/// retry (#11): the failure is a passing one that happened twice, so players may hear that the host can ask again.
/// </summary>
public sealed record DmTurnFailedEvent(long RoundId, int Round, int Attempt, string Error, DateTimeOffset At, bool Regeneration = false,
    bool AutoRetry = false);
