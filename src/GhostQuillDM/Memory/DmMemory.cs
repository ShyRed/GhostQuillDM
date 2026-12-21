namespace GhostQuillDM.Memory;

/// <summary>A round's summary as the Archivist wrote it (#17), public.</summary>
public sealed record RoundSummary(int Round, string Text);

/// <summary>
/// A memory retrieval offers the DM's prompt (#20 fills it, ADR-0011): a fact or summary with its round, importance and visibility, ranked by
/// the retrieval (best first). The prompt takes whole memories in that order while they fit their cap.
/// </summary>
public sealed record RetrievedMemory(long Id, int Round, string Kind, string Text, int Importance, string Visibility);

/// <summary>
/// What a retrieval is asked for one DM turn: the adventure, the round being written, its language, and the text the turn is about (this round's
/// actions and the newest rounds), which a retrieval scores memories against.
/// </summary>
public sealed record MemoryQuery(long AdventureId, int Round, string Language, string Text);

/// <summary>
/// The hook #20 fills (spec §6 Layers, 4: memories retrieved by recency, importance, relevance and entity overlap). Until then
/// <see cref="NoMemoryRetrieval"/> retrieves nothing and the section stays empty.
/// </summary>
public interface IMemoryRetrieval
{
    /// <summary>The memories that bear on the turn, best first; the prompt takes as many as its cap holds.</summary>
    Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default);
}

/// <summary>Retrieves nothing: the memories section of the DM's prompt stays empty until #20.</summary>
public sealed class NoMemoryRetrieval : IMemoryRetrieval
{
    public Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RetrievedMemory>>([]);
}

/// <summary>
/// The memory a DM turn's prompt reads (#19, spec §6, ADR-0025), read once the turn has waited for the Archivist:
/// <list type="bullet">
/// <item><see cref="Synopsis"/>: the synopsis of the story so far (#21; empty before the first chapter closed).</item>
/// <item><see cref="Threads"/>: the open threads, oldest first.</item>
/// <item><see cref="Summaries"/>: the summary of every archived round before this one that has one, oldest first (a round the Archivist has not
/// reached, that an admin skipped, or whose summary it dropped as invalid has none, and stays verbatim); <see cref="Chapters"/>: the closed chapters
/// (#21), oldest first, with their summaries (empty when none of its rounds had one): the compacted rounds show a closed chapter by its summary, and
/// the current scene is the open chapter, the rounds after the newest of them.</item>
/// <item><see cref="Cards"/>: the adventure's entity cards as of now, retired ones included, DM-only fields and notes included, and
/// <see cref="Matcher"/>, the alias trigger over their trigger terms (<see cref="EntityCards.TriggerTerms"/>).</item>
/// <item><see cref="Memories"/>: what the retrieval offers (#20).</item>
/// <item><see cref="VerbatimFrom"/> and <see cref="SummariesFrom"/>: where the turns before left the verbatim window and the compacted summaries;
/// this turn starts there and only moves them on.</item>
/// </list>
/// </summary>
public sealed record DmMemory(
    string Synopsis,
    IReadOnlyList<OpenThread> Threads,
    IReadOnlyList<RoundSummary> Summaries,
    IReadOnlyList<ChapterText> Chapters,
    IReadOnlyList<EntityCard> Cards,
    AliasMatcher Matcher,
    IReadOnlyList<RetrievedMemory> Memories,
    int VerbatimFrom,
    int SummariesFrom = 0)
{
    /// <summary>No memory at all (a fresh adventure): every section empty.</summary>
    public static DmMemory Empty { get; } = new("", [], [], [], [], new AliasMatcher([]), [], 0);
}
