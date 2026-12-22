using GhostQuillDM.Data;

namespace GhostQuillDM.Memory;

/// <summary>
/// Reads the memory a DM turn's prompt shows (#19, spec §6, ADR-0025; <see cref="DmMemory"/>): the open threads, the round summaries, the closed
/// chapters and the synopsis (#21), the entity cards as of now with their trigger (<see cref="CardIndex"/>), the verbatim window the turns before left, and
/// what the retrieval offers (<see cref="IMemoryRetrieval"/>, #20). DM-only facts and card fields are read too: they are for the DM; nothing here
/// reaches players.
/// </summary>
public sealed class DmMemoryReader(Db db, CardIndex cards, IMemoryRetrieval retrieval)
{
    /// <summary>
    /// The memory for the DM turn of round <paramref name="round"/>. <paramref name="players"/>: today's player characters, whose names trigger no
    /// card; <paramref name="sources"/>: what the turn is about (each of this round's actions as the DM reads them, and the newest DM turn), which
    /// the retrieval reads with the current scene's summaries after them (<see cref="SceneText"/>); <paramref name="actions"/>: how many of them, from
    /// the first, are actions (#69); <paramref name="room"/>: the code points of the prompt's memories section, which decide how many memories it
    /// offers (<see cref="FtsMemoryRetrieval.LimitFor"/>).
    /// </summary>
    public async Task<DmMemory> ReadAsync(long adventureId, int round, string language, IReadOnlyList<string> players, IReadOnlyList<string> sources,
        int actions, int room, CancellationToken ct = default)
    {
        List<OpenThread> threads;
        var summaries = new List<RoundSummary>();
        string synopsis;
        List<ChapterText> chapters;
        int from;
        int summariesFrom;
        await using (var connection = await db.OpenAsync(ct))
        await using (var transaction = connection.BeginTransaction(deferred: true))
        {
            threads = await MemoryStore.OpenThreadsAsync(connection, transaction, adventureId, ct);
            await using (var find = connection.Command(
                "SELECT round, text FROM memories WHERE adventure_id = $id AND kind = 'round_summary' AND round < $round ORDER BY round, id", transaction)
                .With("$id", adventureId).With("$round", round))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    summaries.Add(new RoundSummary(reader.GetInt32(0), reader.GetString(1)));
                }
            }
            // The closed chapters and the synopsis (#21): a chapter closes only once its rounds are final, so every one is before this round.
            (synopsis, var closed) = await ChapterStore.ForPromptAsync(connection, transaction, adventureId, ct);
            chapters = [.. closed.Where(c => c.LastRound < round).Select(c => new ChapterText(c.Number, c.FirstRound, c.LastRound, c.Summary))];
            // Where the finished turns before this round left the window and the summaries (both only move on); a regeneration of this round starts
            // where its first attempt did.
            await using (var find = connection.Command(
                """
                SELECT COALESCE(MAX(d.verbatim_from), 0), COALESCE(MAX(d.summaries_from), 0) FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                WHERE r.adventure_id = $id AND r.number < $round AND d.status = 'done'
                """, transaction).With("$id", adventureId).With("$round", round))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                (from, summariesFrom) = (reader.GetInt32(0), reader.GetInt32(1));
            }
        }
        var (all, matcher) = await cards.GetAsync(adventureId, players, ct);
        // One summary per round (the newest, should a round ever have two).
        var perRound = summaries.GroupBy(s => s.Round).Select(g => g.Last()).ToList();
        // Every round from where the turns before left the compaction is shown, compacted or verbatim: their summaries are not retrieved.
        var memories = await retrieval.RetrieveAsync(new MemoryQuery(adventureId, round, language, [.. sources, SceneText(perRound, chapters, round)], all,
            matcher, players, Math.Min(from, summariesFrom), FtsMemoryRetrieval.LimitFor(room), actions, room), ct);
        return new DmMemory(synopsis, threads, perRound, chapters, all, matcher, memories, from, summariesFrom);
    }

    /// <summary>
    /// The current scene as the retrieval reads it (#20): the summaries of the open chapter's rounds (#21: those after the newest closed chapter),
    /// oldest first.
    /// </summary>
    internal static string SceneText(IReadOnlyList<RoundSummary> summaries, IReadOnlyList<ChapterText> chapters, int round)
    {
        var start = chapters.Where(c => c.LastRound < round).Select(c => c.LastRound).DefaultIfEmpty(-1).Max();
        return string.Join("\n", summaries.Where(s => s.Round > start && s.Round < round).Select(s => s.Text));
    }
}
