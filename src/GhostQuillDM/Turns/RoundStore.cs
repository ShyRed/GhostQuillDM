using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>A round's DM turn that has just started: the attempt to write, and the round's actions it resolves.</summary>
public sealed record TurnStart(TurnJob Job, IReadOnlyList<RevealedAction> Actions);

/// <summary>One round of the event log as the DM's prompt shows it: the actions, then the DM turn that resolved them.</summary>
public sealed record PastRound(int Number, IReadOnlyList<RevealedAction> Actions, string Narration);

/// <summary>
/// Reads and writes the player phase of the event log (ADR-0001, ADR-0015): the players' actions per round, and the moment a
/// round's DM turn starts. Each write and its feed event commit in one transaction (ADR-0013); the caller publishes the returned
/// events after the commit.
/// </summary>
public sealed class RoundStore(Db db)
{
    public enum PlayResult { Done, NotFound, Finished, NotActive, NoCharacter, DmTurnStarted, InvalidRound }

    /// <summary>The adventure's newest round and the state of its DM turn.</summary>
    private sealed record Current(long RoundId, int Round, string Phase, string? Error);

    /// <summary>
    /// Stores the user's action for round <paramref name="round"/>, or replaces it while the round's player phase lasts. The first
    /// action of a character in a round appends an <see cref="TurnEventTypes.ActionSubmitted"/> event, without its text. If every
    /// character with a player has then acted, the round's DM turn starts in the same transaction (<see cref="TurnStart"/>).
    /// Refused unless the adventure is Active, the user has a character with a player in it, and <paramref name="round"/> is the
    /// round whose player phase is open.
    /// </summary>
    public async Task<(PlayResult Result, List<FeedEvent> Events, TurnStart? Start)> SubmitAsync(long adventureId, long userId, int round,
        string text, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var events = new List<FeedEvent>();
        var refusal = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct);
        if (refusal != PlayResult.Done)
        {
            return (refusal, events, null);
        }
        long characterId;
        string name;
        await using (var find = connection.Command("SELECT id, name FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (PlayResult.NoCharacter, events, null);
            }
            characterId = reader.GetInt64(0);
            name = reader.GetString(1);
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is null || round < current.Round || (round == current.Round && current.Phase != Phases.Players))
        {
            return (PlayResult.DmTurnStarted, events, null);
        }
        if (round > current.Round)
        {
            return (PlayResult.InvalidRound, events, null);
        }
        bool first;
        await using (var exists = connection.Command("SELECT COUNT(*) FROM actions WHERE round_id = $round AND character_id = $character", transaction)
            .With("$round", current.RoundId).With("$character", characterId))
        {
            first = (long)(await exists.ExecuteScalarAsync(ct))! == 0;
        }
        await using (var upsert = connection.Command(
            """
            INSERT INTO actions (round_id, character_id, character_name, kind, text, created_at, updated_at)
            VALUES ($round, $character, $name, 'action', $text, $now, $now)
            ON CONFLICT (round_id, character_id) DO UPDATE SET character_name = excluded.character_name, text = excluded.text,
                updated_at = excluded.updated_at
            """, transaction)
            .With("$round", current.RoundId).With("$character", characterId).With("$name", name).With("$text", text)
            .With("$now", AdventureStore.Timestamp(now)))
        {
            await upsert.ExecuteNonQueryAsync(ct);
        }
        if (first)
        {
            var data = JsonSerializer.Serialize(new ActionSubmittedEvent(current.RoundId, current.Round, characterId, name, now),
                AppJsonContext.Default.ActionSubmittedEvent);
            events.Add(await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.ActionSubmitted, data, now, null, ct));
        }
        TurnStart? start = null;
        await using (var waiting = connection.Command(
            """
            SELECT COUNT(*) FROM characters c
            WHERE c.adventure_id = $id AND c.user_id IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM actions a WHERE a.round_id = $round AND a.character_id = c.id)
            """, transaction).With("$id", adventureId).With("$round", current.RoundId))
        {
            if ((long)(await waiting.ExecuteScalarAsync(ct))! == 0)
            {
                (start, var started) = await StartTurnAsync(connection, transaction, adventureId, current, forced: false, now, ct);
                events.Add(started);
            }
        }
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, events, start);
    }

    /// <summary>
    /// The host starts the DM turn of round <paramref name="round"/> now: from the player phase (characters without an action are
    /// holding back), or again after its newest attempt failed, as a new attempt. Refused unless the adventure is Active, while the
    /// turn is being written, and for any round but the newest (a stale page must not start a round nobody could act in yet).
    /// </summary>
    public async Task<(PlayResult Result, FeedEvent? Event, TurnStart? Start)> ForceTurnAsync(long adventureId, int round, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var refusal = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct);
        if (refusal != PlayResult.Done)
        {
            return (refusal, null, null);
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is not null && round > current.Round)
        {
            return (PlayResult.InvalidRound, null, null);
        }
        if (current is not { Phase: Phases.Players or Phases.Failed } || round != current.Round)
        {
            return (PlayResult.DmTurnStarted, null, null);
        }
        var (start, appended) = await StartTurnAsync(connection, transaction, adventureId, current, forced: true, now, ct);
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, appended, start);
    }

    /// <summary>The adventure's newest round as <paramref name="userId"/> sees it (see <see cref="RoundResponse"/>).</summary>
    public async Task<RoundResponse> ViewAsync(long adventureId, long userId, int actionMaxLength, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var finished = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct) == PlayResult.Finished;
        long? myCharacterId;
        await using (var mine = connection.Command("SELECT id FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        {
            myCharacterId = await mine.ExecuteScalarAsync(ct) as long?;
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is null)
        {
            return new RoundResponse(null, null, Phases.None, null, [], myCharacterId, null, actionMaxLength);
        }
        // During the player phase: who acts in it now. Afterwards: the round's actions as recorded when its DM turn started.
        await using var list = connection.Command(current.Phase == Phases.Players
            ? """
              SELECT c.id, c.name, u.username, EXISTS (SELECT 1 FROM actions a WHERE a.round_id = $round AND a.character_id = c.id)
              FROM characters c JOIN users u ON u.id = c.user_id
              WHERE c.adventure_id = $id
              ORDER BY c.id
              """
            : """
              SELECT a.character_id, a.character_name, u.username, a.kind = 'action'
              FROM actions a LEFT JOIN characters c ON c.id = a.character_id LEFT JOIN users u ON u.id = c.user_id
              WHERE a.round_id = $round
              ORDER BY a.character_id IS NULL, a.character_id, a.id
              """, transaction).With("$id", adventureId).With("$round", current.RoundId);
        var characters = new List<PhaseCharacter>();
        await using (var reader = await list.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                characters.Add(new PhaseCharacter(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetString(1), reader.GetNullableString(2),
                    reader.GetInt64(3) != 0));
            }
        }
        OwnAction? own = null;
        if (myCharacterId is { } character)
        {
            await using var find = connection.Command(
                "SELECT text, updated_at FROM actions WHERE round_id = $round AND character_id = $character AND kind = 'action'", transaction)
                .With("$round", current.RoundId).With("$character", character);
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                own = new OwnAction(reader.GetString(0), AdventureStore.ParseTime(reader.GetString(1)));
            }
        }
        return new RoundResponse(current.RoundId, current.Round, finished ? Phases.Finished : current.Phase, current.Error, characters,
            myCharacterId, own, actionMaxLength);
    }

    /// <summary>
    /// The rounds before <paramref name="beforeRound"/> whose DM turn is stored, newest first until their narrations together pass
    /// <paramref name="maxChars"/>, returned oldest first with their actions. The prompt trims them further (DmPrompts.Turn).
    /// </summary>
    public async Task<List<PastRound>> HistoryAsync(long adventureId, int beforeRound, int maxChars, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var narrations = new List<(int Number, string Text)>();
        await using (var find = connection.Command(
            """
            SELECT r.number, (SELECT d.text FROM dm_turns d WHERE d.round_id = r.id AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1)
            FROM rounds r WHERE r.adventure_id = $id AND r.number < $before
            ORDER BY r.number DESC
            """, transaction).With("$id", adventureId).With("$before", beforeRound))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            var total = 0;
            while (total <= maxChars && await reader.ReadAsync(ct))
            {
                if (reader.GetNullableString(1) is not { } text)
                {
                    continue;
                }
                narrations.Add((reader.GetInt32(0), text));
                total += text.Length;
            }
        }
        if (narrations.Count == 0)
        {
            return [];
        }
        var actions = new Dictionary<int, List<RevealedAction>>();
        await using (var find = connection.Command(
            """
            SELECT r.number, a.character_id, a.character_name, a.kind, a.text
            FROM actions a JOIN rounds r ON r.id = a.round_id
            WHERE r.adventure_id = $id AND r.number >= $oldest AND r.number < $before
            ORDER BY r.number, a.character_id IS NULL, a.character_id, a.id
            """, transaction).With("$id", adventureId).With("$oldest", narrations[^1].Number).With("$before", beforeRound))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var number = reader.GetInt32(0);
                if (!actions.TryGetValue(number, out var list))
                {
                    actions[number] = list = [];
                }
                list.Add(Revealed(reader, 1));
            }
        }
        return [.. narrations.AsEnumerable().Reverse().Select(n => new PastRound(n.Number, actions.GetValueOrDefault(n.Number) ?? [], n.Text))];
    }

    private static async Task<PlayResult> RefuseUnlessActiveAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        await using var command = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", adventureId);
        return await command.ExecuteScalarAsync(ct) is not string state
            ? PlayResult.NotFound
            : AdventureText.ParseState(state) switch
            {
                AdventureState.Active => PlayResult.Done,
                AdventureState.Finished => PlayResult.Finished,
                _ => PlayResult.NotActive,
            };
    }

    private static async Task<Current?> CurrentAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var command = connection.Command(
            """
            SELECT r.id, r.number, d.status, d.error FROM rounds r
            LEFT JOIN dm_turns d ON d.round_id = r.id AND d.attempt = (SELECT MAX(attempt) FROM dm_turns WHERE round_id = r.id)
            WHERE r.adventure_id = $id
            ORDER BY r.number DESC LIMIT 1
            """, transaction).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        var phase = reader.GetNullableString(2) switch
        {
            null => Phases.Players,
            "pending" => Phases.Writing,
            "failed" => Phases.Failed,
            _ => Phases.Done,
        };
        return new Current(reader.GetInt64(0), reader.GetInt32(1), phase, phase == Phases.Failed ? reader.GetNullableString(3) : null);
    }

    /// <summary>
    /// Ends the round's player phase, or starts its DM turn again after a failed attempt: records every character with a player that
    /// has no action as holding back (only the first time), adds a pending attempt, and appends the
    /// <see cref="TurnEventTypes.DmTurnStarted"/> event that reveals the round's actions.
    /// </summary>
    private static async Task<(TurnStart Start, FeedEvent Event)> StartTurnAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, Current current, bool forced, DateTimeOffset now, CancellationToken ct)
    {
        if (current.Phase == Phases.Players)
        {
            await using var holding = connection.Command(
                """
                INSERT INTO actions (round_id, character_id, character_name, kind, text, created_at, updated_at)
                SELECT $round, c.id, c.name, 'holding_back', '', $now, $now FROM characters c
                WHERE c.adventure_id = $id AND c.user_id IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM actions a WHERE a.round_id = $round AND a.character_id = c.id)
                ORDER BY c.id
                """, transaction).With("$id", adventureId).With("$round", current.RoundId).With("$now", AdventureStore.Timestamp(now));
            await holding.ExecuteNonQueryAsync(ct);
        }
        var job = await TurnStore.NewAttemptAsync(connection, transaction, adventureId, current.Round, now, ct);
        var actions = new List<RevealedAction>();
        await using (var find = connection.Command(
            """
            SELECT character_id, character_name, kind, text FROM actions WHERE round_id = $round
            ORDER BY character_id IS NULL, character_id, id
            """, transaction).With("$round", current.RoundId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                actions.Add(Revealed(reader, 0));
            }
        }
        var data = JsonSerializer.Serialize(new DmTurnStartedEvent(job.RoundId, job.Round, job.Attempt, forced, actions, now),
            AppJsonContext.Default.DmTurnStartedEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.DmTurnStarted, data, now, null, ct);
        return (new TurnStart(job, actions), appended);
    }

    /// <summary>An action read from the columns character_id, character_name, kind, text starting at <paramref name="first"/>.</summary>
    private static RevealedAction Revealed(SqliteDataReader reader, int first) => new(
        reader.IsDBNull(first) ? null : reader.GetInt64(first), reader.GetString(first + 1), reader.GetString(first + 2) == "holding_back",
        reader.GetString(first + 3));
}
