namespace GhostQuillDM.Memory;

/// <summary>A round the Archivist has recorded: whether it closed a scene, and how many of its operations the server dropped.</summary>
public sealed record ArchivedRoundView(int Round, bool SceneEnded, int Dropped, DateTimeOffset ArchivedAt);

/// <summary>
/// One memory: a round summary or a fact (<see cref="Kind"/>), with its round, importance, visibility and entity names.
/// <see cref="EntityCards"/> links each name, in the same order, to the card it stands for now (its name or an alias), or null when no card
/// answers to it (#18): links are resolved when read, so a card created or given an alias later links earlier facts too.
/// </summary>
public sealed record MemoryItem(long Id, int Round, string Kind, string Text, int Importance, string Visibility, List<string> Entities,
    List<long?> EntityCards);

/// <summary>
/// An entity card as admins see it (#18): its state now (the newest value of each field), the fields whose newest value is pinned, the round
/// it was created in, where it came from (<c>archivist</c>, <c>character</c> with the character it was seeded from, or <c>host</c>, #22), its whole history (every
/// value it was given, oldest first; aliases one per line), its notes, and whether it is active and shares a name with another active card or
/// with a player character (<see cref="SharedName"/>: an NPC's seeded card, or a card whose name a player character took later, ADR-0023).
/// </summary>
public sealed record CardView(long Id, string Name, string Kind, List<string> Aliases, string Description, string Visibility, string Status, int Round,
    string Origin, long? CharacterId, List<string> Pinned, List<CardValue> History, List<CardNote> Notes, bool SharedName = false);

/// <summary>One entry of a thread's history: the change of round <see cref="Round"/>, the thread's status after it, and its note.</summary>
public sealed record ThreadEntryView(int Round, string Change, string Status, string Note);

/// <summary>A thread: its title, the round that opened it, its status now (its newest entry's) and its whole history.</summary>
public sealed record ThreadView(long Id, string Title, int Round, string Status, List<ThreadEntryView> Entries);

/// <summary>
/// The Archivist's job of one final round in the turn-final outbox: its state, tries, last error code, and when a pending job is tried next
/// (null: as soon as the rounds before it are done, or once the host chooses a provider while it waits for one, <see cref="WaitingForProvider"/>, #90).
/// </summary>
public sealed record ArchivistJobView(int Round, string State, int Attempts, string? Error, DateTimeOffset? NextAttemptAt = null,
    bool WaitingForProvider = false);

/// <summary>
/// An adventure's memory as admins see it (<c>GET /api/admin/adventures/{id}/memory</c>), DM-only facts and cards included.
/// <see cref="Chapters"/> are its closed chapters (#21), <see cref="Synopses"/> the synopsis's history (newest first, the first the current one) and
/// <see cref="ChapterJobs"/> the chapters hook's jobs.
/// </summary>
public sealed record AdventureMemoryResponse(long AdventureId, string Title, List<ArchivedRoundView> Rounds, List<MemoryItem> Memories,
    List<ThreadView> Threads, List<ArchivistJobView> Jobs, List<CardView> Cards, List<ChapterView> Chapters, List<SynopsisView> Synopses,
    List<ArchivistJobView> ChapterJobs);

/// <summary>
/// An admin's request to rebuild an adventure's memory (<c>POST /api/admin/adventures/{id}/memory/rebuild</c>): from round
/// <see cref="FromRound"/> on (default 0, the whole adventure).
/// </summary>
public sealed record MemoryRebuildRequest(int? FromRound);

/// <summary>
/// Where the rebuild started (the round asked for, or an earlier one whose job had been given up) and how many final rounds it queued for the
/// Archivist, and the round the chapters close again from (#21: the first round of the chapter containing <see cref="FromRound"/>).
/// </summary>
public sealed record MemoryRebuildResponse(int FromRound, int Rounds, int ChaptersFrom = 0);

/// <summary>Error codes of the Archivist (stored as a job's last error, never provider or player text) and of the rebuild.</summary>
public static class MemoryErrors
{
    /// <summary>The Archivist's reply held nothing the server could store: the job is tried again.</summary>
    public const string ArchivistInvalid = "archivist_invalid";

    /// <summary>A DM turn waited for the running Archivist as long as it may and stopped it; the job is set aside (not failed) and runs again after the turn.</summary>
    public const string ArchivistPreempted = "archivist_preempted";

    /// <summary>The chapter summary's reply was empty (#21): the chapters job is tried again.</summary>
    public const string ChapterInvalid = "chapter_invalid";

    /// <summary>The synopsis's reply was empty (#21): the chapters job is tried again.</summary>
    public const string SynopsisInvalid = "synopsis_invalid";

    /// <summary>The host asked to end a chapter that has no final round yet: it would end with a single round (#21).</summary>
    public const string ChapterJustStarted = "chapter_just_started";

    /// <summary>A rebuild named a round below 0, or a round that is not a whole number.</summary>
    public const string InvalidRound = "invalid_round";

    /// <summary>A rebuild's body is not a JSON object of the expected shape.</summary>
    public const string InvalidRequest = "invalid_request";
}
