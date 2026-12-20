namespace GhostQuillDM.Memory;

/// <summary>A round the Archivist has recorded: whether it closed a scene, and how many of its operations the server dropped.</summary>
public sealed record ArchivedRoundView(int Round, bool SceneEnded, int Dropped, DateTimeOffset ArchivedAt);

/// <summary>One memory: a round summary or a fact (<see cref="Kind"/>), with its round, importance, visibility and entity names.</summary>
public sealed record MemoryItem(long Id, int Round, string Kind, string Text, int Importance, string Visibility, List<string> Entities);

/// <summary>One entry of a thread's history: the change of round <see cref="Round"/>, the thread's status after it, and its note.</summary>
public sealed record ThreadEntryView(int Round, string Change, string Status, string Note);

/// <summary>A thread: its title, the round that opened it, its status now (its newest entry's) and its whole history.</summary>
public sealed record ThreadView(long Id, string Title, int Round, string Status, List<ThreadEntryView> Entries);

/// <summary>
/// The Archivist's job of one final round in the turn-final outbox: its state, tries, last error code, and when a pending job is tried next
/// (null: as soon as the rounds before it are done).
/// </summary>
public sealed record ArchivistJobView(int Round, string State, int Attempts, string? Error, DateTimeOffset? NextAttemptAt = null);

/// <summary>An adventure's memory as admins see it (<c>GET /api/admin/adventures/{id}/memory</c>), DM-only facts included.</summary>
public sealed record AdventureMemoryResponse(long AdventureId, string Title, List<ArchivedRoundView> Rounds, List<MemoryItem> Memories,
    List<ThreadView> Threads, List<ArchivistJobView> Jobs);

/// <summary>
/// An admin's request to rebuild an adventure's memory (<c>POST /api/admin/adventures/{id}/memory/rebuild</c>): from round
/// <see cref="FromRound"/> on (default 0, the whole adventure).
/// </summary>
public sealed record MemoryRebuildRequest(int? FromRound);

/// <summary>
/// Where the rebuild started (the round asked for, or an earlier one whose job had been given up) and how many final rounds it queued for the
/// Archivist.
/// </summary>
public sealed record MemoryRebuildResponse(int FromRound, int Rounds);

/// <summary>Error codes of the Archivist (stored as a job's last error, never provider or player text) and of the rebuild.</summary>
public static class MemoryErrors
{
    /// <summary>The Archivist's reply held nothing the server could store: the job is tried again.</summary>
    public const string ArchivistInvalid = "archivist_invalid";

    /// <summary>A DM turn waited for the running Archivist as long as it may and stopped it; the job is set aside (not failed) and runs again after the turn.</summary>
    public const string ArchivistPreempted = "archivist_preempted";

    /// <summary>A rebuild named a round below 0, or a round that is not a whole number.</summary>
    public const string InvalidRound = "invalid_round";

    /// <summary>A rebuild's body is not a JSON object of the expected shape.</summary>
    public const string InvalidRequest = "invalid_request";
}
