using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The Archivist's memory in the database (migration 0014, ADR-0021; entity cards: migration 0016, ADR-0023, <see cref="EntityCardStore"/>): reads
/// what a job needs from the event log, stores a validated result with its round as provenance, drops and re-enqueues rounds for a rebuild, and
/// shows it all to admins. Every row the Archivist writes is derived from the event log.
/// </summary>
public sealed class MemoryStore(Db db, ProviderStore providers, TokenCalibrationStore calibration)
{
    /// <summary>The context size a provider gets when it has none (the default of a new provider).</summary>
    private const int DefaultContextSize = 8192;

    /// <summary>
    /// What the Archivist reads for the final turn <paramref name="turn"/>; null when the adventure is gone. The round's actions are read as the
    /// players wrote them (<c>actions.text</c>), never their condensed versions.
    /// </summary>
    public async Task<ArchivistInput?> ReadInputAsync(TurnFinal turn, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        string language;
        long? providerId;
        await using (var find = connection.Command("SELECT language, provider_id FROM adventures WHERE id = $id", transaction).With("$id", turn.AdventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            language = reader.GetString(0);
            providerId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        var characters = await PlayerCharactersAsync(connection, transaction, turn.AdventureId, turn.Round, ct);
        var actions = new List<RevealedAction>();
        await using (var find = connection.Command(
            "SELECT character_id, character_name, kind, text FROM actions WHERE round_id = $round ORDER BY character_id IS NULL, character_id, id", transaction)
            .With("$round", turn.RoundId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                actions.Add(new RevealedAction(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetString(1), reader.GetString(2) == "holding_back",
                    reader.GetString(3)));
            }
        }
        var rolls = new List<ArchivedRoll>();
        await using (var find = connection.Command(
            "SELECT character_name, attribute, difficulty, die, modifier, total, success FROM rolls WHERE round_id = $round ORDER BY check_index", transaction)
            .With("$round", turn.RoundId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rolls.Add(new ArchivedRoll(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                    reader.GetInt32(5), reader.GetBoolean(6)));
            }
        }
        var open = await OpenThreadsAsync(connection, transaction, turn.AdventureId, ct);
        // The cards as they were in this round, also in a rebuild: later ones (a card seeded or kept from a later round) are not shown or checked.
        var cards = await EntityCardStore.CardsAsync(connection, transaction, turn.AdventureId, turn.Round, ct);
        // The utility model's own context and calibration (#19, ADR-0025).
        var found = providerId is { } provider ? await providers.GetAsync(provider, ct) : null;
        var contextSize = found?.UtilityContext ?? DefaultContextSize;
        var perToken = found is null ? TokenEstimates.Seed(language) : await calibration.CharsPerTokenAsync(found.Id, found.UtilityModelOrNarration, language, ct);
        var names = await CharacterNamesAsync(connection, transaction, turn, ct);
        var players = await CurrentPlayersAsync(connection, transaction, turn.AdventureId, ct);
        // The names the host gave cards are taken in every round, also in this one if it is older than the edit (#22, ADR-0030).
        var hostTerms = await EntityCardStore.HostTermsAsync(connection, transaction, turn.AdventureId, ct);
        return new ArchivistInput(turn.AdventureId, turn.Round, language, providerId, contextSize, characters, actions, rolls, turn.Text, open, cards, names,
            players, perToken, hostTerms)
        {
            Earlier = await EarlierAsync(connection, transaction, turn.AdventureId, turn.Round, ct),
            EarlierActions = await EarlierActionsAsync(connection, transaction, turn.AdventureId, turn.Round, ct),
            Withheld = await WithheldAsync(connection, transaction, turn.AdventureId, turn.Round, ct),
        };
    }

    /// <summary>
    /// What the secret guard compares a reply about round <paramref name="round"/> with (#68): the memories of the rounds before it, and the
    /// descriptions and public notes the cards had while they were public (<see cref="PublicCardTextsAsync"/>). The same in a rebuild, which drops the memories of the
    /// later rounds first.
    /// </summary>
    private static async Task<List<EarlierText>> EarlierAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        CancellationToken ct)
    {
        var earlier = new List<EarlierText>();
        await using (var find = connection.Command(
            """
            SELECT m.round, m.text, m.visibility = 'dm_only',
                   (SELECT group_concat(e.name, char(10)) FROM memory_entities e WHERE e.memory_id = m.id)
            FROM memories m WHERE m.adventure_id = $id AND m.round < $round ORDER BY m.round, m.id
            """, transaction).With("$id", adventureId).With("$round", round))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                earlier.Add(new EarlierText(reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? [] : reader.GetString(3).Split('\n')));
            }
        }
        earlier.AddRange(await PublicCardTextsAsync(connection, transaction, adventureId, round, ct));
        return earlier;
    }

    /// <summary>
    /// Every description and public note a card had at the end of a round before <paramref name="round"/> in which it was public, with the first such round:
    /// one written while the card was DM-only told the players nothing. The host's of this round count too: they are dated with the newest final round.
    /// </summary>
    private static async Task<List<EarlierText>> PublicCardTextsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        CancellationToken ct)
    {
        var values = new List<(long Card, int Round, string Field, string Value, bool Host)>();
        await using (var find = connection.Command(
            """
            SELECT v.card_id AS card, v.round AS round, v.field, v.value, v.source = 'host', v.id AS id FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id AND v.field IN ('description', 'visibility') AND (v.round < $round OR (v.round = $round AND v.source = 'host'))
            UNION ALL
            SELECT n.card_id, n.round, 'note', n.text, n.source = 'host', n.id FROM card_notes n JOIN entity_cards c ON c.id = n.card_id
            WHERE c.adventure_id = $id AND n.visibility = 'public' AND (n.round < $round OR (n.round = $round AND n.source = 'host'))
            ORDER BY card, round, id
            """, transaction).With("$id", adventureId).With("$round", round))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                values.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4)));
            }
        }
        var shown = new List<EarlierText>();
        foreach (var card in values.GroupBy(v => v.Card))
        {
            var visibility = "";
            // What is on the card and no player has seen yet: its newest description, and the notes; each with whether the host wrote it.
            var description = (Text: "", Host: false);
            var notes = new List<(string Text, bool Host)>();
            foreach (var written in card.GroupBy(v => v.Round))
            {
                var shownByHost = false;
                foreach (var value in written)
                {
                    switch (value.Field)
                    {
                        case EntityCards.Description: description = (value.Value, value.Host); break;
                        case EntityCards.Visibility: (visibility, shownByHost) = (value.Value, value.Host); break;
                        default: notes.Add((value.Value, value.Host)); break;
                    }
                }
                if (visibility == ArchivistSchema.Public)
                {
                    shown.AddRange(notes.Append(description).Where(t => t.Text.Length > 0)
                        .Select(t => new EarlierText(written.Key, t.Text, false, [], Card: true, Host: t.Host || shownByHost)));
                    description = ("", false);
                    notes.Clear();
                }
            }
        }
        return shown;
    }

    /// <summary>The texts the secret guard made DM-only in the rounds before <paramref name="round"/>.</summary>
    private static async Task<HashSet<string>> WithheldAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        CancellationToken ct)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        await using var find = connection.Command(
            "SELECT withheld FROM round_archives WHERE adventure_id = $id AND round < $round AND withheld <> ''", transaction).With("$id", adventureId).With("$round", round);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            texts.UnionWith(reader.GetString(0).Split('\n'));
        }
        return texts;
    }

    /// <summary>The actions the players took in the rounds before <paramref name="round"/>, holding back aside.</summary>
    private static async Task<List<EarlierAction>> EarlierActionsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        CancellationToken ct)
    {
        var actions = new List<EarlierAction>();
        await using var find = connection.Command(
            """
            SELECT r.number, a.character_name, a.text FROM actions a JOIN rounds r ON r.id = a.round_id
            WHERE r.adventure_id = $id AND r.number < $round AND a.kind <> 'holding_back' ORDER BY r.number, a.id
            """, transaction).With("$id", adventureId).With("$round", round);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            actions.Add(new EarlierAction(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }
        return actions;
    }

    /// <summary>
    /// The names of the characters that were player characters in round <paramref name="round"/>, in the order they were created: joined by
    /// then (<c>joined_round</c>, #14) and not yet gone (<c>left_round</c> after it, or still played). Not the cast of today, so a rebuild checks
    /// a round's card operations against the players of that round, as its first pass did (ADR-0023).
    /// </summary>
    private static async Task<List<string>> PlayerCharactersAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        CancellationToken ct)
    {
        var characters = new List<string>();
        await using var find = connection.Command(
            """
            SELECT name FROM characters WHERE adventure_id = $id AND COALESCE(joined_round, 0) <= $round
            AND (left_round > $round OR (left_round IS NULL AND status = 'playing'))
            ORDER BY created_at, id
            """, transaction).With("$id", adventureId).With("$round", round);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            characters.Add(reader.GetString(0));
        }
        return characters;
    }

    internal static async Task<string> LanguageAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command("SELECT language FROM adventures WHERE id = $id", transaction).With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) as string ?? "en";
    }

    /// <summary>
    /// The names no card of the round may take or be a word of (ADR-0023): those of the round's player characters
    /// (<see cref="PlayerCharactersAsync"/>), and in a live pass also those of every character that has a player now, which closes the race of
    /// a character created while the pass runs. A pass a rebuild queued (<c>archivist_rebuilds</c>) checks the round's player characters
    /// only, so a character who took a name later never costs a card that was valid then; the alias trigger leaves such a card out of that
    /// character's mentions instead (<see cref="EntityCards.TriggerTerms"/>).
    /// </summary>
    private static async Task<List<string>> CharacterNamesAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinal turn,
        CancellationToken ct)
    {
        var names = await PlayerCharactersAsync(connection, transaction, turn.AdventureId, turn.Round, ct);
        await using (var rebuilt = connection.Command("SELECT EXISTS (SELECT 1 FROM archivist_rebuilds WHERE round_id = $round)", transaction)
            .With("$round", turn.RoundId))
        {
            if (await rebuilt.ExecuteScalarAsync(ct) is long found && found != 0)
            {
                return names;
            }
        }
        names.AddRange((await CurrentPlayersAsync(connection, transaction, turn.AdventureId, ct)).Where(p => !names.Exists(n => StoryNames.Same(n, p))));
        return names;
    }

    /// <summary>The names of the characters that have a player now, in the order they were created.</summary>
    internal static async Task<List<string>> CurrentPlayersAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var names = new List<string>();
        await using var find = connection.Command(
            "SELECT name FROM characters WHERE adventure_id = $id AND user_id IS NOT NULL ORDER BY created_at, id", transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    /// <summary>
    /// Whether a DM turn of the adventure is being written: an attempt started after <paramref name="since"/> is pending (an Archivist pass gives
    /// way to it). An older pending attempt is one whose failure could not be recorded; it must not hold the Archivist up for ever.
    /// </summary>
    public async Task<bool> DmTurnBeingWrittenAsync(long adventureId, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT EXISTS (SELECT 1 FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                           WHERE r.adventure_id = $id AND d.status = 'pending' AND d.created_at > $since)
            """).With("$id", adventureId).With("$since", AdventureStore.Timestamp(since));
        return await find.ExecuteScalarAsync(ct) is long found && found != 0;
    }

    /// <summary>The adventure's open threads, oldest first, each with its newest note.</summary>
    internal static async Task<List<OpenThread>> OpenThreadsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct) =>
        [.. (await ThreadStatesAsync(connection, transaction, adventureId, ct)).Where(t => t.Status == "open").Select(t => new OpenThread(t.Id, t.Title, t.Note))];

    /// <summary>Every thread of the adventure, oldest first, with its status and newest note: the host's view of secrets in the Codex (#22).</summary>
    internal static async Task<List<CodexThread>> CodexThreadsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct) =>
        [.. (await ThreadStatesAsync(connection, transaction, adventureId, ct)).Select(t => new CodexThread(t.Id, t.Title, t.Round, t.Status, t.Note))];

    /// <summary>The adventure's DM-only facts, by round: the host's view of secrets in the Codex (#22).</summary>
    internal static async Task<List<CodexFact>> SecretFactsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var facts = new List<CodexFact>();
        await using var find = connection.Command(
            "SELECT round, text, importance FROM memories WHERE adventure_id = $id AND kind = 'fact' AND visibility = 'dm_only' ORDER BY round, id",
            transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            facts.Add(new CodexFact(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2)));
        }
        return facts;
    }

    /// <summary>Every thread of the adventure with its state: the status and note of its newest entry.</summary>
    private static async Task<List<(long Id, string Title, int Round, string Status, string Note)>> ThreadStatesAsync(SqliteConnection connection,
        SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        var threads = new List<(long, string, int, string, string)>();
        await using var find = connection.Command(
            """
            SELECT t.id, t.title, t.round, e.status, e.note FROM threads t
            JOIN thread_entries e ON e.id = (SELECT x.id FROM thread_entries x WHERE x.thread_id = t.id ORDER BY x.round DESC, x.id DESC LIMIT 1)
            WHERE t.adventure_id = $id ORDER BY t.id
            """, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            threads.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4)));
        }
        return threads;
    }

    /// <summary>
    /// Stores a validated result for the final turn <paramref name="turn"/>, in the transaction that marks its Archivist job done (ADR-0017), so it
    /// is stored exactly once: the archived round, the summary, the facts with their entities, the thread changes in order, and the card
    /// operations. A change to a thread that is no longer open (defensively: the jobs of an adventure run one after another) is dropped and
    /// counted. The card operations are checked again against the cards as they are now (a card seeded from a character or a value the host
    /// pinned while the pass ran), and those that no longer hold are dropped and counted. Then the NPC characters the DM has been told about
    /// by this round get their cards (<see cref="EntityCardStore.SeedNpcsAsync"/>).
    /// </summary>
    public static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinal turn, ArchivistResult result,
        DateTimeOffset now, ILogger? logger = null, CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        // Which changes still hold, applied one after another to the threads open now (and those the result opens itself).
        var open = (await OpenThreadsAsync(connection, transaction, turn.AdventureId, ct)).Select(t => t.Id).ToHashSet();
        var openedHere = new HashSet<int>();
        var kept = new List<(ValidThreadChange Change, int Index)>();
        var dropped = result.Dropped.Count(ArchivistDrops.Counts);
        foreach (var (change, index) in result.ThreadChanges.Select((c, i) => (c, i)))
        {
            if (change.Change == ArchivistSchema.Open)
            {
                openedHere.Add(index);
                kept.Add((change, index));
                continue;
            }
            var holds = change.OpenedBy is { } by ? openedHere.Contains(by) : change.ThreadId is { } id && open.Contains(id);
            if (!holds)
            {
                dropped++;
                continue;
            }
            kept.Add((change, index));
            if (change.Change == ArchivistSchema.Resolve && change.OpenedBy is { } opener)
            {
                openedHere.Remove(opener);
            }
            else if (change.Change == ArchivistSchema.Resolve)
            {
                open.Remove(change.ThreadId!.Value);
            }
        }
        // Checked again against the cards and characters of this round as they are now: a value may have been pinned, a card seeded, a
        // character created or a card made or renamed by the host (#22) while the pass ran. If nothing of the result holds any more, the round is
        // still archived, empty: it was gone through, and trying it again would ask the same.
        var language = await LanguageAsync(connection, transaction, turn.AdventureId, ct);
        var cards = CardRules.Validate(result.CardRequest, new CardContext(
            await EntityCardStore.CardsAsync(connection, transaction, turn.AdventureId, turn.Round, ct),
            await CharacterNamesAsync(connection, transaction, turn, ct), turn.Round, language,
            await EntityCardStore.HostTermsAsync(connection, transaction, turn.AdventureId, ct)));
        var later = cards.Dropped.Count(ArchivistDrops.Counts) - result.Cards.Dropped.Count(ArchivistDrops.Counts);
        if (later > 0)
        {
            // Codes only, as for the pass's own drops.
            logger?.LogWarning("The Archivist's result for round {Round} of adventure {Adventure} had {Count} more invalid operation(s) when stored: {Codes}",
                turn.Round, turn.AdventureId, later, string.Join(", ", cards.Dropped));
        }
        dropped += later;
        await using (var insert = connection.Command(
            """
            INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, dropped, archived_at, withheld)
            VALUES ($round_id, $adventure, $round, $turn, $scene, $dropped, $at, $withheld)
            """, transaction)
            .With("$round_id", turn.RoundId).With("$adventure", turn.AdventureId).With("$round", turn.Round).With("$turn", turn.DmTurnId)
            .With("$scene", result.SceneEnded).With("$dropped", dropped).With("$at", at).With("$withheld", string.Join('\n', result.Withheld)))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        if (result.Summary is { } summary)
        {
            await InsertMemoryAsync(connection, transaction, turn, ArchivistSchema.RoundSummary, summary, result.SummaryImportance, ArchivistSchema.Public, [], at, ct);
        }
        foreach (var fact in result.Facts)
        {
            await InsertMemoryAsync(connection, transaction, turn, ArchivistSchema.Fact, fact.Text, fact.Importance, fact.Visibility, fact.Entities, at, ct);
        }
        await EntityCardStore.ApplyAsync(connection, transaction, turn, cards.Valid, now, ct);
        await EntityCardStore.SeedNpcsAsync(connection, transaction, turn.AdventureId, turn.Round, now, logger, ct);
        var ids = new Dictionary<int, long>();
        foreach (var (change, index) in kept)
        {
            long threadId;
            if (change.Change == ArchivistSchema.Open)
            {
                await using var insert = connection.Command(
                    "INSERT INTO threads (adventure_id, round_id, round, title, created_at) VALUES ($adventure, $round_id, $round, $title, $at) RETURNING id",
                    transaction)
                    .With("$adventure", turn.AdventureId).With("$round_id", turn.RoundId).With("$round", turn.Round).With("$title", change.Title).With("$at", at);
                threadId = (long)(await insert.ExecuteScalarAsync(ct))!;
                ids[index] = threadId;
            }
            else
            {
                threadId = change.OpenedBy is { } by ? ids[by] : change.ThreadId!.Value;
            }
            await using (var entry = connection.Command(
                """
                INSERT INTO thread_entries (thread_id, round_id, round, change, status, note, created_at)
                VALUES ($thread, $round_id, $round, $change, $status, $note, $at)
                """, transaction)
                .With("$thread", threadId).With("$round_id", turn.RoundId).With("$round", turn.Round).With("$change", change.Change)
                .With("$status", change.Change == ArchivistSchema.Resolve ? "resolved" : "open").With("$note", change.Note).With("$at", at))
            {
                await entry.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task InsertMemoryAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinal turn, string kind, string text,
        int importance, string visibility, IReadOnlyList<string> entities, string at, CancellationToken ct)
    {
        long id;
        await using (var insert = connection.Command(
            """
            INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
            VALUES ($adventure, $round_id, $round, $kind, $text, $importance, $visibility, $at) RETURNING id
            """, transaction)
            .With("$adventure", turn.AdventureId).With("$round_id", turn.RoundId).With("$round", turn.Round).With("$kind", kind).With("$text", text)
            .With("$importance", importance).With("$visibility", visibility).With("$at", at))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        foreach (var (name, position) in entities.Select((n, i) => (n, i)))
        {
            await using var entity = connection.Command("INSERT INTO memory_entities (memory_id, position, name) VALUES ($memory, $position, $name)", transaction)
                .With("$memory", id).With("$position", position).With("$name", name);
            await entity.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// The rebuild (ADR-0021), part of a command of the adventure: drops what the Archivist derived from round <paramref name="fromRound"/> and
    /// every later round (their archived rounds, memories, threads they opened and thread entries), and replaces those rounds' Archivist jobs
    /// with new pending ones for every final round from <paramref name="fromRound"/> on, which the outbox then runs in round order. Later rounds
    /// go too because each round's Archivist reads the threads the rounds before it left. If the Archivist's job of an earlier round was given
    /// up, the rebuild starts from that round instead: the outbox runs a hook's rounds in order, so the later ones would wait for it for ever.
    /// New job ids mean a run still under way for a dropped job can no longer record anything. Returns the round it started from and the rounds
    /// queued, or null when the adventure does not exist.
    /// </summary>
    public async Task<MemoryRebuildResponse?> RebuildAsync(long adventureId, int fromRound, string hook, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var exists = connection.Command("SELECT 1 FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        {
            if (await exists.ExecuteScalarAsync(ct) is null)
            {
                return null;
            }
        }
        await using (var failed = connection.Command(
            "SELECT MIN(round) FROM turn_final_jobs WHERE adventure_id = $id AND hook = $hook AND state = 'failed' AND round < $from", transaction)
            .With("$id", adventureId).With("$hook", hook).With("$from", fromRound))
        {
            if (await failed.ExecuteScalarAsync(ct) is long given)
            {
                fromRound = (int)given;
            }
        }
        // The rounds that were archived are rebuilt: their passes check the round's player characters only. A final round not archived yet
        // gets its first pass, live, with today's player characters too.
        await using (var mark = connection.Command(
            "INSERT OR IGNORE INTO archivist_rebuilds (round_id) SELECT round_id FROM round_archives WHERE adventure_id = $id AND round >= $from", transaction)
            .With("$id", adventureId).With("$from", fromRound))
        {
            await mark.ExecuteNonQueryAsync(ct);
        }
        await using (var drop = connection.Command("DELETE FROM round_archives WHERE adventure_id = $id AND round >= $from", transaction)
            .With("$id", adventureId).With("$from", fromRound))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        await EntityCardStore.DropDerivedAsync(connection, transaction, adventureId, fromRound, ct);
        // The dropped memories leave the index at once; the rounds' new ones are indexed before the next retrieval (#20). No index is made here.
        await MemoryIndex.SyncAsync(connection, transaction, adventureId, create: false, ct);
        await using (var drop = connection.Command("DELETE FROM turn_final_jobs WHERE adventure_id = $id AND hook = $hook AND round >= $from", transaction)
            .With("$id", adventureId).With("$hook", hook).With("$from", fromRound))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        int queued;
        await using (var enqueue = connection.Command(
            """
            INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at)
            SELECT adventure_id, id, number, $hook, $now FROM rounds
            WHERE adventure_id = $id AND number >= $from AND final_dm_turn_id IS NOT NULL ORDER BY number
            """, transaction)
            .With("$id", adventureId).With("$hook", hook).With("$from", fromRound).With("$now", AdventureStore.Timestamp(now)))
        {
            queued = await enqueue.ExecuteNonQueryAsync(ct);
        }
        // The chapters built on the dropped rounds go too, and close again once their rounds are archived again (#21, ADR-0027).
        var chaptersFrom = await ChapterStore.DropDerivedAsync(connection, transaction, adventureId, fromRound, ChapterHook.HookName, now, ct);
        await transaction.CommitAsync(ct);
        return new MemoryRebuildResponse(fromRound, queued, chaptersFrom);
    }

    /// <summary>The adventure's memory as admins see it (DM-only facts included), and its Archivist jobs; null when the adventure does not exist.</summary>
    public async Task<AdventureMemoryResponse?> ViewAsync(long adventureId, string hook, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        string title;
        await using (var find = connection.Command("SELECT title FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        {
            if (await find.ExecuteScalarAsync(ct) is not string found)
            {
                return null;
            }
            title = found;
        }
        var rounds = new List<ArchivedRoundView>();
        await using (var find = connection.Command(
            "SELECT round, scene_ended, dropped, archived_at FROM round_archives WHERE adventure_id = $id ORDER BY round", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rounds.Add(new ArchivedRoundView(reader.GetInt32(0), reader.GetBoolean(1), reader.GetInt32(2), AdventureStore.ParseTime(reader.GetString(3))));
            }
        }
        var entities = new Dictionary<long, List<string>>();
        await using (var find = connection.Command(
            """
            SELECT e.memory_id, e.name FROM memory_entities e JOIN memories m ON m.id = e.memory_id
            WHERE m.adventure_id = $id ORDER BY e.memory_id, e.position
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var memoryId = reader.GetInt64(0);
                if (!entities.TryGetValue(memoryId, out var names))
                {
                    entities[memoryId] = names = [];
                }
                names.Add(reader.GetString(1));
            }
        }
        var (cards, folded, players) = await EntityCardStore.ViewAsync(connection, transaction, adventureId, ct);
        var byName = EntityCards.ByName(folded, players);
        long? Link(string name) => byName.TryGetValue(AliasMatcher.Key(name), out var card) ? card : null;
        var memories = new List<MemoryItem>();
        await using (var find = connection.Command(
            """
            SELECT id, round, kind, text, importance, visibility FROM memories WHERE adventure_id = $id
            ORDER BY round, kind <> 'round_summary', id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var names = entities.GetValueOrDefault(id) ?? [];
                memories.Add(new MemoryItem(id, reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5),
                    names, [.. names.Select(Link)]));
            }
        }
        var history = new Dictionary<long, List<ThreadEntryView>>();
        await using (var find = connection.Command(
            """
            SELECT e.thread_id, e.round, e.change, e.status, e.note FROM thread_entries e JOIN threads t ON t.id = e.thread_id
            WHERE t.adventure_id = $id ORDER BY e.thread_id, e.round, e.id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var threadId = reader.GetInt64(0);
                if (!history.TryGetValue(threadId, out var entries))
                {
                    history[threadId] = entries = [];
                }
                entries.Add(new ThreadEntryView(reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            }
        }
        var threads = (await ThreadStatesAsync(connection, transaction, adventureId, ct))
            .Select(t => new ThreadView(t.Id, t.Title, t.Round, t.Status, history.GetValueOrDefault(t.Id) ?? [])).ToList();
        var (chapters, synopses) = await ChapterStore.ViewAsync(connection, transaction, adventureId, ct);
        return new AdventureMemoryResponse(adventureId, title, rounds, memories, threads, await JobsAsync(connection, transaction, adventureId, hook, ct), cards,
            chapters, synopses, await JobsAsync(connection, transaction, adventureId, ChapterHook.HookName, ct));
    }

    /// <summary>The jobs of <paramref name="hook"/> for the adventure's final rounds, by round.</summary>
    private static async Task<List<ArchivistJobView>> JobsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, string hook,
        CancellationToken ct)
    {
        var jobs = new List<ArchivistJobView>();
        await using var find = connection.Command(
            $"""
            SELECT j.round, j.state, j.attempts, j.last_error, j.next_attempt_at, {TurnFinality.WaitsForProvider}
            FROM turn_final_jobs j JOIN adventures a ON a.id = j.adventure_id WHERE j.adventure_id = $id AND j.hook = $hook ORDER BY j.round
            """, transaction)
            .With("$id", adventureId).With("$hook", hook);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            jobs.Add(new ArchivistJobView(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetNullableString(3),
                reader.IsDBNull(4) ? null : AdventureStore.ParseTime(reader.GetString(4)), reader.GetBoolean(5)));
        }
        return jobs;
    }
}
