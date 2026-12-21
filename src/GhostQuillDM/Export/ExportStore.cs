using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Export;

/// <summary>
/// Reads an adventure for its export (#26, ADR-0031) in one read transaction, so the event log, the memory derived from it and the feed come from the
/// same snapshot: an Archivist pass or a DM turn committing meanwhile is either wholly in the export or not at all. Free of roles:
/// <see cref="ExportService"/> decides who may export. What it leaves out is decided here: the actions, rolls and condensed versions of a round whose DM
/// turn has not started (their authors' alone, ADR-0015), the invite code, join requests and blocks, the provider's address and keys, users' accounts
/// beyond their names, the call log, turn final jobs, the memory index and the vectors.
/// </summary>
public sealed class ExportStore(Db db)
{
    /// <summary>The adventure's export as of now; null when it does not exist.</summary>
    public async Task<AdventureExport?> ReadAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        if (await AdventureAsync(connection, transaction, adventureId, ct) is not { } adventure)
        {
            return null;
        }
        var characters = (await CharacterStore.ListAsync(connection, transaction, adventureId, ct)).Select(Character).ToList();
        return new AdventureExport(AdventureExport.FormatName, AdventureExport.CurrentVersion, now, adventure,
            await PlayersAsync(connection, transaction, adventureId, ct), characters, await BibleAsync(connection, transaction, adventureId, ct),
            await RoundsAsync(connection, transaction, adventureId, ct), await MemoryAsync(connection, transaction, adventureId, ct),
            await FeedAsync(connection, transaction, adventureId, ct), await UsageAsync(connection, transaction, adventureId, ct));
    }

    private static async Task<ExportAdventure?> AdventureAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        ExportAdventure adventure;
        await using (var find = connection.Command(
            """
            SELECT a.title, a.state, a.language, u.username, a.premise, a.genre, a.tone, a.lines, a.veils, a.death_mode, a.attribute_min, a.attribute_max,
                   a.max_hp, a.max_players, a.turn_deadline_seconds, p.name, a.created_at, a.paused_at
            FROM adventures a JOIN users u ON u.id = a.host_id LEFT JOIN providers p ON p.id = a.provider_id
            WHERE a.id = $id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            adventure = new ExportAdventure(adventureId, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9), [],
                reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13), reader.IsDBNull(14) ? null : reader.GetInt64(14),
                reader.GetNullableString(15), Time(reader, 16), NullableTime(reader, 17));
        }
        await using (var find = connection.Command("SELECT name FROM adventure_attributes WHERE adventure_id = $id ORDER BY position", transaction)
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                adventure.Attributes.Add(reader.GetString(0));
            }
        }
        return adventure;
    }

    private static async Task<List<ExportPlayer>> PlayersAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var players = new List<ExportPlayer>();
        await using var find = connection.Command(
            """
            SELECT u.username, p.joined_at FROM adventure_players p JOIN users u ON u.id = p.user_id
            WHERE p.adventure_id = $id ORDER BY p.joined_at, p.user_id
            """, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            players.Add(new ExportPlayer(reader.GetString(0), Time(reader, 1)));
        }
        return players;
    }

    private static ExportCharacter Character(Character c)
    {
        var cast = c.CastOrPlaying;
        return new ExportCharacter(c.Id, c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background,
            [.. c.Attributes.Select(a => new ExportAttributeValue(a.Name, a.Value))], c.Hp, c.MaxHp, c.Down, c.Dead, [.. c.Conditions], [.. c.Inventory], c.Notes,
            cast.Status, c.Username, cast.FormerUsername, cast.Departure, cast.JoinedRound, cast.LeftRound, cast.DiedRound, c.CreatedAt, c.UpdatedAt);
    }

    private static async Task<ExportBible?> BibleAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command("SELECT status, text, error, updated_at, edited_at FROM campaign_bibles WHERE adventure_id = $id",
            transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ExportBible(reader.GetString(0), reader.GetString(1), reader.GetNullableString(2), Time(reader, 3), NullableTime(reader, 4))
            : null;
    }

    /// <summary>
    /// The event log: every round with its attempts, and the actions and rolls of the rounds whose DM turn has started (it has an attempt). Before
    /// that, an action and a roll are their author's alone: not even the host may read them (ADR-0015).
    /// </summary>
    private static async Task<List<ExportRound>> RoundsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var rounds = new Dictionary<long, ExportRound>();
        await using (var find = connection.Command(
            """
            SELECT r.id, r.number, r.created_at, r.paused_ms, r.deadline_passed_at, f.attempt, r.final_at
            FROM rounds r LEFT JOIN dm_turns f ON f.id = r.final_dm_turn_id
            WHERE r.adventure_id = $id ORDER BY r.number
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rounds[reader.GetInt64(0)] = new ExportRound(reader.GetInt32(1), Time(reader, 2), reader.GetInt64(3), NullableTime(reader, 4),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5), NullableTime(reader, 6), [], [], []);
            }
        }
        await using (var find = connection.Command(
            """
            SELECT a.round_id, a.id, a.character_id, a.character_name, a.kind, a.text, a.condensed_state, a.condensed_text, a.condensed_error,
                   a.created_at, a.updated_at
            FROM actions a JOIN rounds r ON r.id = a.round_id
            WHERE r.adventure_id = $id AND EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = a.round_id)
            ORDER BY a.round_id, a.id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rounds[reader.GetInt64(0)].Actions.Add(new ExportAction(reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetNullableString(7), reader.GetNullableString(8), Time(reader, 9),
                    Time(reader, 10)));
            }
        }
        await using (var find = connection.Command(
            """
            SELECT o.round_id, o.character_id, o.character_name, o.attribute, o.difficulty, o.modifier, o.die, o.total, o.success, d.attempt,
                   o.check_index, o.rolled_at
            FROM rolls o JOIN rounds r ON r.id = o.round_id JOIN dm_turns d ON d.id = o.dm_turn_id
            WHERE r.adventure_id = $id AND EXISTS (SELECT 1 FROM dm_turns t WHERE t.round_id = o.round_id)
            ORDER BY o.round_id, o.check_index
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rounds[reader.GetInt64(0)].Rolls.Add(new ExportRoll(reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetBoolean(8), reader.GetInt32(9),
                    reader.GetInt32(10), Time(reader, 11)));
            }
        }
        var reads = await ReadsAsync(connection, transaction, adventureId, ct);
        await using (var find = connection.Command(
            """
            SELECT d.round_id, d.id, d.attempt, d.kind, d.auto_retry, d.status, d.text, d.error, d.mechanics, d.mechanics_error, d.prompt_tokens,
                   d.completion_tokens, d.finish_reason, d.verbatim_from, d.summaries_from, d.created_at, d.finished_at
            FROM dm_turns d JOIN rounds r ON r.id = d.round_id
            WHERE r.adventure_id = $id ORDER BY d.round_id, d.attempt
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var mechanics = TurnStore.ReadMechanics(reader.GetString(8))
                    .Select(t => new ExportTag(t.Kind, t.Character, t.Attribute, t.Difficulty, t.Amount, t.Text, t.CharacterId)).ToList();
                rounds[reader.GetInt64(0)].Attempts.Add(new ExportAttempt(reader.GetInt32(2), reader.GetString(3), reader.GetBoolean(4), reader.GetString(5),
                    reader.GetString(6), reader.GetNullableString(7), mechanics, reader.GetNullableString(9), NullableInt(reader, 10), NullableInt(reader, 11),
                    reader.GetNullableString(12), NullableInt(reader, 13), NullableInt(reader, 14), reads.GetValueOrDefault(reader.GetInt64(1)) ?? [],
                    Time(reader, 15), NullableTime(reader, 16)));
            }
        }
        return [.. rounds.Values.OrderBy(r => r.Number)];
    }

    /// <summary>What the DM read of each action, by attempt (its row id).</summary>
    private static async Task<Dictionary<long, List<ExportReading>>> ReadsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var reads = new Dictionary<long, List<ExportReading>>();
        await using var find = connection.Command(
            """
            SELECT t.dm_turn_id, t.action_id, t.reading
            FROM dm_turn_reads t JOIN dm_turns d ON d.id = t.dm_turn_id JOIN rounds r ON r.id = d.round_id
            WHERE r.adventure_id = $id ORDER BY t.dm_turn_id, t.action_id
            """, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var attempt = reader.GetInt64(0);
            if (!reads.TryGetValue(attempt, out var list))
            {
                reads[attempt] = list = [];
            }
            list.Add(new ExportReading(reader.GetInt64(1), reader.GetString(2)));
        }
        return reads;
    }

    /// <summary>
    /// The memory, by the export's own queries, so the file's contract never follows a screen's view (only a card's state comes from
    /// <see cref="EntityCardStore.CardsAsync"/>, the domain's fold of its values). Every list oldest first: archived rounds by round, memories by
    /// round (the summary first) and id, threads by id with their entries by round and id, cards by round and id with their values and notes by
    /// round and id, chapters by their first round, synopses by id (the current one last).
    /// </summary>
    private static async Task<ExportMemory> MemoryAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        var archived = new List<ExportArchivedRound>();
        await Rows(connection, transaction, adventureId,
            "SELECT round, scene_ended, dropped, archived_at FROM round_archives WHERE adventure_id = $id ORDER BY round",
            r => archived.Add(new ExportArchivedRound(r.GetInt32(0), r.GetBoolean(1), r.GetInt32(2), Time(r, 3))), ct);

        var cards = await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct);
        var byName = EntityCards.ByName(cards, await MemoryStore.CurrentPlayersAsync(connection, transaction, adventureId, ct));
        // A fact's entity name links, when read, to the card it is the name or alias of (ADR-0023).
        long? Link(string name) => byName.TryGetValue(AliasMatcher.Key(name), out var card) ? card : null;
        var entities = new Dictionary<long, List<string>>();
        await Rows(connection, transaction, adventureId,
            "SELECT e.memory_id, e.name FROM memory_entities e JOIN memories m ON m.id = e.memory_id WHERE m.adventure_id = $id ORDER BY e.memory_id, e.position",
            r => Add(entities, r.GetInt64(0), r.GetString(1)), ct);
        var memories = new List<ExportMemoryItem>();
        await Rows(connection, transaction, adventureId,
            "SELECT id, round, kind, text, importance, visibility FROM memories WHERE adventure_id = $id ORDER BY round, kind <> 'round_summary', id",
            r =>
            {
                var names = entities.GetValueOrDefault(r.GetInt64(0)) ?? [];
                memories.Add(new ExportMemoryItem(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), names,
                    [.. names.Select(Link)]));
            }, ct);

        var entries = new Dictionary<long, List<ExportThreadEntry>>();
        await Rows(connection, transaction, adventureId,
            """
            SELECT e.thread_id, e.round, e.change, e.status, e.note FROM thread_entries e JOIN threads t ON t.id = e.thread_id
            WHERE t.adventure_id = $id ORDER BY e.thread_id, e.round, e.id
            """,
            r => Add(entries, r.GetInt64(0), new ExportThreadEntry(r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4))), ct);
        var threads = new List<ExportThread>();
        await Rows(connection, transaction, adventureId, "SELECT id, title, round FROM threads WHERE adventure_id = $id ORDER BY id", r =>
        {
            var history = entries.GetValueOrDefault(r.GetInt64(0)) ?? [];
            // A thread's state is its newest entry's (ADR-0021).
            threads.Add(new ExportThread(r.GetInt64(0), r.GetString(1), r.GetInt32(2), history.Count > 0 ? history[^1].Status : "open", history));
        }, ct);

        var values = new Dictionary<long, List<ExportCardValue>>();
        await Rows(connection, transaction, adventureId,
            """
            SELECT v.card_id, v.round, v.field, v.value, v.pinned, v.source FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id ORDER BY v.card_id, v.round, v.id
            """,
            r => Add(values, r.GetInt64(0), new ExportCardValue(r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetString(5))), ct);
        var exported = cards.Select(c => new ExportCard(c.Id, c.Name, c.Kind, [.. c.Aliases], c.Description, c.Visibility, c.Status, c.Round, c.Origin,
            c.CharacterId, [.. EntityCards.Fields.Where(c.IsPinned)], values.GetValueOrDefault(c.Id) ?? [],
            [.. c.Notes.Select(n => new ExportCardNote(n.Round, n.Text, n.Visibility, n.Source))])).ToList();

        var chapters = new List<ExportChapter>();
        await Rows(connection, transaction, adventureId,
            "SELECT first_round, last_round, closed_by, summary, rounds_summarized, pinned, closed_at FROM chapters WHERE adventure_id = $id ORDER BY first_round",
            r => chapters.Add(new ExportChapter(chapters.Count + 1, r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
                r.GetBoolean(5), Time(r, 6))), ct);
        var synopses = new List<ExportSynopsis>();
        await Rows(connection, transaction, adventureId,
            "SELECT through_round, chapters, text, pinned, created_at FROM synopses WHERE adventure_id = $id ORDER BY id",
            r => synopses.Add(new ExportSynopsis(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetBoolean(3), Time(r, 4))), ct);

        return new ExportMemory(archived, memories, threads, exported, chapters, await ChapterEndsAsync(connection, transaction, adventureId, ct), synopses);
    }

    /// <summary>Runs <paramref name="sql"/> for the adventure and hands each row to <paramref name="read"/>.</summary>
    private static async Task Rows(SqliteConnection connection, SqliteTransaction transaction, long adventureId, string sql, Action<SqliteDataReader> read,
        CancellationToken ct)
    {
        await using var find = connection.Command(sql, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            read(reader);
        }
    }

    private static void Add<T>(Dictionary<long, List<T>> lists, long key, T item)
    {
        if (!lists.TryGetValue(key, out var list))
        {
            lists[key] = list = [];
        }
        list.Add(item);
    }

    private static async Task<List<ExportChapterEnd>> ChapterEndsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var ends = new List<ExportChapterEnd>();
        await using var find = connection.Command("SELECT round, requested_at FROM chapter_ends WHERE adventure_id = $id ORDER BY round", transaction)
            .With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ends.Add(new ExportChapterEnd(reader.GetInt32(0), Time(reader, 1)));
        }
        return ends;
    }

    /// <summary>Every stored feed event, its payload as stored: the feed is what everyone at the table saw (ADR-0013), OOC chat included.</summary>
    private static async Task<List<ExportFeedEvent>> FeedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var feed = new List<ExportFeedEvent>();
        await using var find = connection.Command("SELECT id, type, data, created_at FROM feed_events WHERE adventure_id = $id ORDER BY id", transaction)
            .With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            using var data = JsonDocument.Parse(reader.GetString(2));
            feed.Add(new ExportFeedEvent(reader.GetInt64(0), reader.GetString(1), data.RootElement.Clone(), Time(reader, 3)));
        }
        return feed;
    }

    private static async Task<ExportUsage> UsageAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command(
            "SELECT calls, prompt_tokens, completion_tokens, reasoning_tokens, estimated_calls FROM adventure_usage WHERE adventure_id = $id", transaction)
            .With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new ExportUsage(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4))
            : new ExportUsage(0, 0, 0, 0, 0);
    }

    private static DateTimeOffset Time(SqliteDataReader reader, int ordinal) => AdventureStore.ParseTime(reader.GetString(ordinal));

    private static DateTimeOffset? NullableTime(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : Time(reader, ordinal);

    private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
