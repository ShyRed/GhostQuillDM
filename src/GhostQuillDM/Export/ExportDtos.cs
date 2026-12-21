using System.Text.Json;

namespace GhostQuillDM.Export;

// The JSON export (#26, spec §11, ADR-0031): a public contract, "format": "ghostquill-adventure", "version": 1. Adding a field keeps the version;
// renaming, removing or changing the meaning of one raises it. Every list is in the order the server keeps it (oldest first); times are ISO 8601.
// It holds what the host may read of the adventure, and nothing that is derived and rebuilt (the memory index, the vectors), operational (the call
// log, turn final jobs, calibrations) or anyone's credential (API keys, password hashes, sessions, the invite code), and of other users only their
// names. An action, roll or condensed version whose round's DM turn has not started is its author's alone and is left out.

/// <summary>An exported adventure: what it is, who plays, the characters, the campaign bible, the event log, its memory, the feed and its token totals.</summary>
public sealed record AdventureExport(
    string Format,
    int Version,
    DateTimeOffset ExportedAt,
    ExportAdventure Adventure,
    List<ExportPlayer> Players,
    List<ExportCharacter> Characters,
    ExportBible? Bible,
    List<ExportRound> Rounds,
    ExportMemory Memory,
    List<ExportFeedEvent> Feed,
    ExportUsage Usage)
{
    public const string FormatName = "ghostquill-adventure";
    public const int CurrentVersion = 1;
}

/// <summary>
/// The adventure's settings and state. <see cref="Host"/> is the host's username, <see cref="Provider"/> the name of its provider (null: none); the
/// invite code is an access credential and is never exported.
/// </summary>
public sealed record ExportAdventure(
    long Id,
    string Title,
    string State,
    string Language,
    string Host,
    string Premise,
    string Genre,
    string Tone,
    string Lines,
    string Veils,
    string DeathMode,
    List<string> Attributes,
    int AttributeMin,
    int AttributeMax,
    int MaxHp,
    int MaxPlayers,
    long? TurnDeadlineSeconds,
    string? Provider,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PausedAt);

/// <summary>A current player (the host too, once they have a character), by username, and when they joined.</summary>
public sealed record ExportPlayer(string Username, DateTimeOffset JoinedAt);

/// <summary>One attribute value of a character.</summary>
public sealed record ExportAttributeValue(string Name, int Value);

/// <summary>
/// A character's whole sheet and where it stands (<c>playing</c>, <c>written_out</c>, <c>npc</c>): <see cref="Player"/> plays it,
/// <see cref="FormerPlayer"/> did before it lost its player (both usernames; null once that user is deleted), with why (<see cref="Departure"/>) and
/// the rounds whose DM turns were told of its cast changes.
/// </summary>
public sealed record ExportCharacter(
    long Id,
    string Name,
    string Concept,
    string Appearance,
    string Background,
    List<ExportAttributeValue> Attributes,
    int Hp,
    int MaxHp,
    bool Down,
    bool Dead,
    List<string> Conditions,
    List<string> Inventory,
    string Notes,
    string Status,
    string? Player,
    string? FormerPlayer,
    string? Departure,
    int? JoinedRound,
    int? LeftRound,
    int? DiedRound,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The campaign bible (DM-only, the host's to read): its status (<c>pending</c>, <c>done</c>, <c>failed</c> with its error code) and text.</summary>
public sealed record ExportBible(string Status, string Text, string? Error, DateTimeOffset UpdatedAt, DateTimeOffset? EditedAt);

/// <summary>
/// One round of the event log: when its player phase opened, how long its clock stood still, when its deadline passed with nobody acting, which
/// attempt became final and when, its revealed actions and rolls, and every attempt at its DM turn. The round's DM turn is its newest done attempt.
/// </summary>
public sealed record ExportRound(
    int Number,
    DateTimeOffset OpenedAt,
    long PausedMs,
    DateTimeOffset? DeadlinePassedAt,
    int? FinalAttempt,
    DateTimeOffset? FinalAt,
    List<ExportAction> Actions,
    List<ExportRoll> Rolls,
    List<ExportAttempt> Attempts);

/// <summary>
/// A revealed action (<c>action</c>, or <c>holding_back</c> with no text), under the character's name as it was, with its condensed version
/// (<see cref="CondensedState"/> <c>none</c>, <c>pending</c>, <c>done</c>, <c>author</c> or <c>failed</c> with its error code).
/// </summary>
public sealed record ExportAction(
    long Id,
    long? CharacterId,
    string CharacterName,
    string Kind,
    string Text,
    string CondensedState,
    string? CondensedText,
    string? CondensedError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The server's roll for a check request: check <see cref="CheckIndex"/> of attempt <see cref="CheckAttempt"/> of the round before, d20
/// (<see cref="Die"/>) plus the attribute's <see cref="Modifier"/> against the difficulty.
/// </summary>
public sealed record ExportRoll(
    long? CharacterId,
    string CharacterName,
    string Attribute,
    int Difficulty,
    int Modifier,
    int Die,
    int Total,
    bool Success,
    int CheckAttempt,
    int CheckIndex,
    DateTimeOffset RolledAt);

/// <summary>A mechanical tag of an attempt (#13), as the server parsed it, with the character it was tied to (null: nobody playing).</summary>
public sealed record ExportTag(string Kind, string Character, string? Attribute, int? Difficulty, int? Amount, string? Text, long? CharacterId);

/// <summary>What the DM read of an action when it wrote an attempt: <c>full</c>, <c>full_cut</c>, <c>condensed</c> or <c>condensed_cut</c>.</summary>
public sealed record ExportReading(long ActionId, string Reading);

/// <summary>
/// One attempt at a round's DM turn: how it came about (<c>generated</c>, <c>regenerated</c>, <c>edited</c>; <see cref="AutoRetry"/>), its status
/// (<c>pending</c>, <c>done</c>, <c>failed</c> with its error code), the narration without its tags and the tags themselves, its tokens, the
/// verbatim window its prompt began at, and what the DM read of each action.
/// </summary>
public sealed record ExportAttempt(
    int Attempt,
    string Kind,
    bool AutoRetry,
    string Status,
    string Text,
    string? Error,
    List<ExportTag> Mechanics,
    string? MechanicsError,
    int? PromptTokens,
    int? CompletionTokens,
    string? FinishReason,
    int? VerbatimFrom,
    int? SummariesFrom,
    List<ExportReading> Reads,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt);

/// <summary>
/// The adventure's memory, DM-only parts included: the rounds the Archivist recorded, the memories, threads with their history, entity cards with
/// every value and note, the closed chapters, the host's chapter ends and every synopsis (the current one last). Not the memory index or the
/// vectors: both are derived from the memories and made again.
/// </summary>
public sealed record ExportMemory(
    List<ExportArchivedRound> ArchivedRounds,
    List<ExportMemoryItem> Memories,
    List<ExportThread> Threads,
    List<ExportCard> Cards,
    List<ExportChapter> Chapters,
    List<ExportChapterEnd> ChapterEnds,
    List<ExportSynopsis> Synopses);

/// <summary>A round the Archivist recorded: whether it ended a scene, and how many of its operations the server dropped.</summary>
public sealed record ExportArchivedRound(int Round, bool SceneEnded, int Dropped, DateTimeOffset ArchivedAt);

/// <summary>
/// A memory (<c>round_summary</c> or <c>fact</c>) with its importance, visibility and entity names; <see cref="EntityCards"/> links each name to
/// the card it is the name or alias of (null: none).
/// </summary>
public sealed record ExportMemoryItem(long Id, int Round, string Kind, string Text, int Importance, string Visibility, List<string> Entities,
    List<long?> EntityCards);

/// <summary>One change of a thread: its round, what changed, the thread's status after it, and the note.</summary>
public sealed record ExportThreadEntry(int Round, string Change, string Status, string Note);

/// <summary>A plot thread: its title, the round that opened it, its status now and its whole history.</summary>
public sealed record ExportThread(long Id, string Title, int Round, string Status, List<ExportThreadEntry> History);

/// <summary>One value an entity card's field was given, with its round, whether the host pinned it, and who wrote it.</summary>
public sealed record ExportCardValue(int Round, string Field, string Value, bool Pinned, string Source);

/// <summary>A note on an entity card, with its round, visibility and who wrote it.</summary>
public sealed record ExportCardNote(int Round, string Text, string Visibility, string Source);

/// <summary>
/// An entity card: its state now (each field's newest value), the fields pinned now, the round it was made in, where it came from
/// (<c>archivist</c>, <c>character</c>, <c>host</c>) and the character it stands for, and every value and note it ever had.
/// </summary>
public sealed record ExportCard(
    long Id,
    string Name,
    string Kind,
    List<string> Aliases,
    string Description,
    string Visibility,
    string Status,
    int Round,
    string Origin,
    long? CharacterId,
    List<string> Pinned,
    List<ExportCardValue> Values,
    List<ExportCardNote> Notes);

/// <summary>A closed chapter: its number, rounds, why it closed, its summary (from how many round summaries) and whether the host pinned it.</summary>
public sealed record ExportChapter(int Number, int FirstRound, int LastRound, string ClosedBy, string Summary, int RoundsSummarized, bool Pinned,
    DateTimeOffset ClosedAt);

/// <summary>The host's "end chapter": the open chapter ends with round <see cref="Round"/> (host input, kept by a rebuild).</summary>
public sealed record ExportChapterEnd(int Round, DateTimeOffset RequestedAt);

/// <summary>One version of the synopsis: the round and the chapters it covers, its text and whether the host pinned it.</summary>
public sealed record ExportSynopsis(int ThroughRound, int Chapters, string Text, bool Pinned, DateTimeOffset CreatedAt);

/// <summary>A stored feed event as the table saw it (ADR-0013): its id, name and payload (OOC chat is <c>ooc</c>).</summary>
public sealed record ExportFeedEvent(long Id, string Type, JsonElement Data, DateTimeOffset At);

/// <summary>The adventure's token totals (#29), which outlive the call log.</summary>
public sealed record ExportUsage(long Calls, long PromptTokens, long CompletionTokens, long ReasoningTokens, long EstimatedCalls);
