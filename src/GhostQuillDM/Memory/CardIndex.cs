using GhostQuillDM.Data;

namespace GhostQuillDM.Memory;

/// <summary>
/// The entity cards of each adventure as of now, with their alias trigger (<see cref="AliasMatcher"/>) built once over every card's trigger terms
/// (#19, ADR-0025). Kept per adventure and built again only when its cards change: <c>card_versions</c> holds a version per adventure that triggers
/// bump on every change to its cards, values, notes and character links (migration 0018), read with the cards. The player characters' names are
/// part of the key, as they decide which terms trigger (<see cref="EntityCards.TriggerTerms"/>). An adventure's entry is dropped when it is
/// finished or deleted (<see cref="Forget"/>), and the least recently used ones beyond <see cref="Capacity"/>, so DM-only card text does not stay
/// in memory for adventures nobody plays.
/// </summary>
public sealed class CardIndex(Db db)
{
    /// <summary>How many adventures' cards are kept at most.</summary>
    public const int Capacity = 32;

    private sealed record Entry(long Version, string Players, IReadOnlyList<EntityCard> Cards, AliasMatcher Matcher)
    {
        public long Used { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<long, Entry> _entries = [];
    private long _clock;
    private int _builds;

    /// <summary>How often a matcher was built (tests).</summary>
    internal int Builds => Volatile.Read(ref _builds);

    /// <summary>Whether the adventure's cards are kept (tests).</summary>
    internal bool Holds(long adventureId)
    {
        lock (_lock)
        {
            return _entries.ContainsKey(adventureId);
        }
    }

    /// <summary>The adventure's cards as of now (retired ones included) and the matcher over their trigger terms for <paramref name="players"/>.</summary>
    public async Task<(IReadOnlyList<EntityCard> Cards, AliasMatcher Matcher)> GetAsync(long adventureId, IReadOnlyList<string> players,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        long version;
        await using (var find = connection.Command("SELECT COALESCE((SELECT version FROM card_versions WHERE adventure_id = $id), 0)", transaction)
            .With("$id", adventureId))
        {
            version = (long)(await find.ExecuteScalarAsync(ct))!;
        }
        var key = string.Join('\n', players);
        lock (_lock)
        {
            if (_entries.TryGetValue(adventureId, out var known) && known.Version == version && known.Players == key)
            {
                known.Used = ++_clock;
                return (known.Cards, known.Matcher);
            }
        }
        var cards = await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct);
        var entry = new Entry(version, key, cards, new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))));
        Interlocked.Increment(ref _builds);
        lock (_lock)
        {
            entry.Used = ++_clock;
            _entries[adventureId] = entry;
            while (_entries.Count > Capacity)
            {
                _entries.Remove(_entries.MinBy(e => e.Value.Used).Key);
            }
        }
        return (entry.Cards, entry.Matcher);
    }

    /// <summary>Drops the adventure's cards (it was finished or deleted).</summary>
    public void Forget(long adventureId)
    {
        lock (_lock)
        {
            _entries.Remove(adventureId);
        }
    }
}
