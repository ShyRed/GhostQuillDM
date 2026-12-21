using System.Collections.Concurrent;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The entity cards of each adventure as of now, with their alias trigger (<see cref="AliasMatcher"/>) built once over every card's trigger terms
/// (#19, ADR-0025). Kept per adventure and built again only when its cards change: a stamp read with the cards (the count and newest id of the
/// adventure's cards, values and notes, and the character links) tells, since rows are only ever added, or dropped by a rebuild, whose new rows
/// get new ids. The player characters' names are part of the key, as they decide which terms trigger (<see cref="EntityCards.TriggerTerms"/>).
/// </summary>
public sealed class CardIndex(Db db)
{
    private sealed record Entry(string Stamp, IReadOnlyList<EntityCard> Cards, AliasMatcher Matcher);

    private readonly ConcurrentDictionary<long, Entry> _entries = new();

    /// <summary>How often a matcher was built (tests).</summary>
    internal int Builds => _builds;

    private int _builds;

    /// <summary>The adventure's cards as of now (retired ones included) and the matcher over their trigger terms for <paramref name="players"/>.</summary>
    public async Task<(IReadOnlyList<EntityCard> Cards, AliasMatcher Matcher)> GetAsync(long adventureId, IReadOnlyList<string> players,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var stamp = $"{await StampAsync(connection, transaction, adventureId, ct)}\n{string.Join('\n', players)}";
        if (_entries.TryGetValue(adventureId, out var known) && known.Stamp == stamp)
        {
            return (known.Cards, known.Matcher);
        }
        var cards = await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct);
        var entry = new Entry(stamp, cards, new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))));
        Interlocked.Increment(ref _builds);
        _entries[adventureId] = entry;
        return (entry.Cards, entry.Matcher);
    }

    /// <summary>What changes whenever the adventure's cards do.</summary>
    private static async Task<string> StampAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT (SELECT COUNT(*) || ':' || COALESCE(MAX(id), 0) || ':' || COALESCE(SUM(COALESCE(character_id, 0) + COALESCE(linked_round, 0)), 0)
                    FROM entity_cards WHERE adventure_id = $id)
                || '/' || (SELECT COUNT(*) || ':' || COALESCE(MAX(v.id), 0) FROM card_values v JOIN entity_cards e ON e.id = v.card_id WHERE e.adventure_id = $id)
                || '/' || (SELECT COUNT(*) || ':' || COALESCE(MAX(n.id), 0) FROM card_notes n JOIN entity_cards e ON e.id = n.card_id WHERE e.adventure_id = $id)
            """, transaction).With("$id", adventureId);
        return (string)(await find.ExecuteScalarAsync(ct))!;
    }
}
