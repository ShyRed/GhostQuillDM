using GhostQuillDM.Data;

namespace GhostQuillDM.Memory;

/// <summary>
/// Reads the memory a DM turn's prompt shows (#19, spec §6, ADR-0024; <see cref="DmMemory"/>): the open threads, the round summaries and which
/// rounds are archived, the entity cards as of now with their trigger (<see cref="CardIndex"/>), the verbatim window the turns before left, and
/// what the retrieval offers (<see cref="IMemoryRetrieval"/>, #20). DM-only facts and card fields are read too: they are for the DM; nothing here
/// reaches players.
/// </summary>
public sealed class DmMemoryReader(Db db, CardIndex cards, IMemoryRetrieval retrieval)
{
    /// <summary>
    /// The memory for the DM turn of round <paramref name="round"/>. <paramref name="players"/>: today's player characters, whose names trigger no
    /// card; <paramref name="query"/>: what the turn is about, for the retrieval.
    /// </summary>
    public async Task<DmMemory> ReadAsync(long adventureId, int round, string language, IReadOnlyList<string> players, string query,
        CancellationToken ct = default)
    {
        List<OpenThread> threads;
        var summaries = new List<RoundSummary>();
        var archived = new HashSet<int>();
        int from;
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
            await using (var find = connection.Command("SELECT round FROM round_archives WHERE adventure_id = $id AND round < $round", transaction)
                .With("$id", adventureId).With("$round", round))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    archived.Add(reader.GetInt32(0));
                }
            }
            // The window the newest finished turn before this round left; a regeneration of this round starts where its first attempt did.
            await using (var find = connection.Command(
                """
                SELECT COALESCE(MAX(d.verbatim_from), 0) FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                WHERE r.adventure_id = $id AND r.number < $round AND d.status = 'done'
                """, transaction).With("$id", adventureId).With("$round", round))
            {
                from = (int)(long)(await find.ExecuteScalarAsync(ct))!;
            }
        }
        var (all, matcher) = await cards.GetAsync(adventureId, players, ct);
        var memories = await retrieval.RetrieveAsync(new MemoryQuery(adventureId, round, language, query), ct);
        // One summary per round (the newest, should a round ever have two).
        var perRound = summaries.GroupBy(s => s.Round).Select(g => g.Last()).ToList();
        return new DmMemory("", threads, perRound, archived, all, matcher, memories, from);
    }
}
