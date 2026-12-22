namespace GhostQuillDM.Memory;

/// <summary>A round's summary as the Archivist wrote it (#17), public.</summary>
public sealed record RoundSummary(int Round, string Text);

/// <summary>
/// A memory the retrieval offers the DM's prompt (#20, ADR-0011, ADR-0026): a fact or round summary with its round, importance and visibility,
/// in the retrieval's order (<see cref="IMemoryRetrieval"/>). The prompt takes whole memories in that order while they fit their cap, less those
/// it already shows.
/// </summary>
public sealed record RetrievedMemory(long Id, int Round, string Kind, string Text, int Importance, string Visibility);

/// <summary>
/// What a retrieval is asked for one DM turn: the adventure, the round being written, its language, and what the turn is about, which memories are
/// scored against (<see cref="Sources"/>): <see cref="Actions"/>, each of this round's actions as the DM reads them, whose close matches also come
/// before the score's order (#69, <see cref="MemoryScoring.CloseMatches"/>), and <see cref="Background"/>, the newest DM turn and the current scene.
/// <see cref="Cards"/>, <see cref="Matcher"/> and <see cref="Players"/>: the adventure's entity cards as of now with their alias trigger,
/// and the player characters' names, which tell which entities the current scene has (<see cref="MemoryScoring.SharingEntity"/>).
/// <see cref="ShownFrom"/>: the round from which on the prompt shows every round, compacted into its summary or verbatim, as the turns before
/// left it: the summaries of those rounds are not offered (nor ranked against). <see cref="Limit"/>: the most memories to offer.
/// <see cref="Room"/>: the cap of the prompt's memories section in code points, a share of which bounds the close matches.
/// </summary>
public sealed record MemoryQuery(long AdventureId, int Round, string Language, IReadOnlyList<string> Actions, IReadOnlyList<string> Background,
    IReadOnlyList<EntityCard>? Cards = null, AliasMatcher? Matcher = null, IReadOnlyList<string>? Players = null, int? ShownFrom = null,
    int Limit = FtsMemoryRetrieval.DefaultLimit, int Room = FtsMemoryRetrieval.DefaultLimit * FtsMemoryRetrieval.ShortestLine)
{
    /// <summary>All the turn is about: the actions, then the background.</summary>
    public IReadOnlyList<string> Sources => [.. Actions, .. Background];

    /// <summary>The sources as one text, for the alias trigger.</summary>
    public string Text => string.Join("\n", Sources);
}

/// <summary>
/// The memories layer's retrieval (spec §6 Layers, 4: memories retrieved by recency, importance, relevance and entity overlap), the hook #19 left
/// for #20: <see cref="FtsMemoryRetrieval"/>.
/// </summary>
public interface IMemoryRetrieval
{
    /// <summary>
    /// The memories that bear on the turn: the actions' close matches (#69), then the others by their score, best first. The prompt takes as many, in
    /// that order, as its section holds.
    /// </summary>
    Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default);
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
/// <item><see cref="Memories"/>: what the retrieval offers (#20), in its order (<see cref="IMemoryRetrieval"/>).</item>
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
