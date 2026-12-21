using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>
/// A round's DM turn that has just started: the attempt to write, the round's actions it resolves, and the round's check requests with the
/// server's rolls (#13).
/// </summary>
public sealed record TurnStart(TurnJob Job, IReadOnlyList<RevealedAction> Actions, IReadOnlyList<CheckOutcome>? Checks = null);

/// <summary>
/// What storing an action did to its condensed version, for the condenser to follow after the commit (ADR-0016): start a condense
/// job for version <see cref="Version"/> of action <see cref="ActionId"/> (<see cref="Start"/>), or stop the one running, because the
/// action is now short enough to be read whole.
/// </summary>
public sealed record CondenseChange(long ActionId, long Version, bool Start);

/// <summary>One round of the event log as the DM's prompt shows it: the actions, then the DM turn that resolved them.</summary>
public sealed record PastRound(int Number, IReadOnlyList<RevealedAction> Actions, string Narration);

/// <summary>
/// Reads and writes the player phase of the event log (ADR-0001, ADR-0015): the players' actions per round, and the moment a
/// round's DM turn starts. Each write and its feed event commit in one transaction (ADR-0013); the caller publishes the returned
/// events after the commit.
/// </summary>
public sealed class RoundStore(Db db, TurnFinalHooks hooks)
{
    public enum PlayResult
    {
        Done, NotFound, Finished, NotActive, NoCharacter, DmTurnStarted, InvalidRound, NotCondensed, CondensedTooLong, Regenerating, Final, Changed,
        CharacterDead, CharacterDown, NoCheck, AlreadyRolled,
    }

    /// <summary>The columns <see cref="Revealed"/> reads, in its order.</summary>
    private const string RevealedColumns = "character_id, character_name, kind, text, condensed_state, condensed_text, id";

    /// <summary>The adventure's newest round and the state of its DM turn.</summary>
    internal sealed record Current(long RoundId, int Round, string Phase, string? Error);

    /// <summary>
    /// Stores the user's action for round <paramref name="round"/>, or replaces it while the round's player phase lasts. The first
    /// action of a character in a round appends an <see cref="TurnEventTypes.ActionSubmitted"/> event, without its text. The round's
    /// first action closes the edit window of the DM turn before it, which becomes final (<see cref="TurnFinal"/>, ADR-0017). If every
    /// character with a player has then acted, the round's DM turn starts in the same transaction (<see cref="TurnStart"/>).
    /// Refused unless the adventure is Active, the user has a character with a player in it, and <paramref name="round"/> is the
    /// round whose player phase is open, not waiting for the DM turn before it to be regenerated. <paramref name="deadlinePassed"/>: the
    /// round's turn deadline has passed (#12), so this action (the first, if the deadline found nobody acting) starts the DM turn too.
    /// </summary>
    public async Task<(PlayResult Result, List<FeedEvent> Events, TurnStart? Start, CondenseChange? Condense, TurnFinal? Final)> SubmitAsync(
        long adventureId, long userId, int round, string text, int readLimit, DateTimeOffset now, bool deadlinePassed = false, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var events = new List<FeedEvent>();
        var refusal = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct);
        if (refusal != PlayResult.Done)
        {
            return (refusal, events, null, null, null);
        }
        long characterId;
        string name;
        await using (var find = connection.Command("SELECT id, name, dead, hp FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (PlayResult.NoCharacter, events, null, null, null);
            }
            // Out of action (#13): dead in a deadly adventure, Down at 0 HP in a heroic one; it holds back until healed (Down) or for good.
            if (OutOfAction(reader.GetBoolean(2), reader.GetInt32(3)) is { } outOfAction)
            {
                return (outOfAction, events, null, null, null);
            }
            characterId = reader.GetInt64(0);
            name = reader.GetString(1);
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is not null && round == current.Round && current.Phase == Phases.Regenerating)
        {
            return (PlayResult.Regenerating, events, null, null, null);
        }
        if (current is null || round < current.Round || (round == current.Round && current.Phase != Phases.Players))
        {
            return (PlayResult.DmTurnStarted, events, null, null, null);
        }
        if (round > current.Round)
        {
            return (PlayResult.InvalidRound, events, null, null, null);
        }
        // The round's first action closes the edit window of the DM turn before it (later ones find it final).
        var (final, closed) = await TurnStore.CloseEditWindowAsync(connection, transaction, adventureId, hooks.Names, now, ct);
        if (closed is not null)
        {
            events.Add(closed);
        }
        var existing = await OwnActionAsync(connection, transaction, current.RoundId, characterId, ct);
        var first = existing is null;
        var condense = await StoreActionAsync(connection, transaction, current.RoundId, characterId, name, text, readLimit, existing, now, ct);
        if (first)
        {
            var data = JsonSerializer.Serialize(new ActionSubmittedEvent(current.RoundId, current.Round, characterId, name, now),
                AppJsonContext.Default.ActionSubmittedEvent);
            events.Add(await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.ActionSubmitted, data, now, null, ct));
        }
        TurnStart? start = null;
        // Past the deadline the turn starts, marked as its deadline's, even when this action completes the round.
        var everyone = await EveryoneActedAsync(connection, transaction, adventureId, current.RoundId, ct);
        if (everyone || deadlinePassed)
        {
            (start, var started) = await StartTurnAsync(connection, transaction, adventureId, current, forced: !everyone, now, ct, deadline: deadlinePassed);
            events.Add(started);
        }
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, events, start, condense, final);
    }

    /// <summary>Why a character cannot act or roll (#13): dead, or Down at 0 HP (only a heroic adventure leaves one alive at 0 HP); null if it can.</summary>
    private static PlayResult? OutOfAction(bool dead, int hp) => dead ? PlayResult.CharacterDead : hp <= 0 ? PlayResult.CharacterDown : null;

    /// <summary>
    /// Whether every character with a player that can act has an action in the round: dead and Down characters (#13) hold back and are not
    /// waited for.
    /// </summary>
    private static async Task<bool> EveryoneActedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long roundId,
        CancellationToken ct)
    {
        await using var waiting = connection.Command(
            """
            SELECT COUNT(*) FROM characters c
            WHERE c.adventure_id = $id AND c.user_id IS NOT NULL AND c.dead = 0 AND c.hp > 0
              AND NOT EXISTS (SELECT 1 FROM actions a WHERE a.round_id = $round AND a.character_id = c.id)
            """, transaction).With("$id", adventureId).With("$round", roundId);
        return (long)(await waiting.ExecuteScalarAsync(ct))! == 0;
    }

    /// <summary>
    /// Starts the newest round's DM turn if its player phase is open, it has at least one action, and every character that can act has acted.
    /// Run after the "turn final" hooks of a command (ADR-0017): a character the mechanics just killed (#13) is no longer waited for, so the
    /// round may be complete now although it was not when the command's own transaction checked. Nothing otherwise.
    /// </summary>
    public async Task<(List<FeedEvent> Events, TurnStart? Start)> StartIfEveryoneActedAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct) != PlayResult.Done
            || await CurrentAsync(connection, transaction, adventureId, ct) is not { Phase: Phases.Players } current)
        {
            return ([], null);
        }
        bool acted;
        await using (var any = connection.Command("SELECT EXISTS (SELECT 1 FROM actions WHERE round_id = $round AND kind = 'action')", transaction)
            .With("$round", current.RoundId))
        {
            acted = (long)(await any.ExecuteScalarAsync(ct))! != 0;
        }
        if (!acted || !await EveryoneActedAsync(connection, transaction, adventureId, current.RoundId, ct))
        {
            return ([], null);
        }
        var (start, started) = await StartTurnAsync(connection, transaction, adventureId, current, forced: false, now, ct);
        await transaction.CommitAsync(ct);
        return ([started], start);
    }

    /// <summary>A character's action in a round as stored: its id, text, version and condensed state.</summary>
    private sealed record StoredAction(long Id, string Text, long Version, string CondensedState);

    private static async Task<StoredAction?> OwnActionAsync(SqliteConnection connection, SqliteTransaction transaction, long roundId, long characterId,
        CancellationToken ct)
    {
        await using var find = connection.Command(
            "SELECT id, text, version, condensed_state FROM actions WHERE round_id = $round AND character_id = $character AND kind = 'action'",
            transaction).With("$round", roundId).With("$character", characterId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new StoredAction(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3)) : null;
    }

    /// <summary>
    /// Inserts or replaces the action and decides its condensed version (ADR-0016). An action no longer than
    /// <paramref name="readLimit"/> has none. A longer one keeps a condensed version that is pending, done or author-written as long
    /// as its text is unchanged; otherwise (a new or changed text, or condensing failed or never ran) it waits for a new condense job,
    /// under a new version, so a result made from an earlier text is never recorded.
    /// </summary>
    private static async Task<CondenseChange?> StoreActionAsync(SqliteConnection connection, SqliteTransaction transaction, long roundId,
        long characterId, string name, string text, int readLimit, StoredAction? existing, DateTimeOffset now, CancellationToken ct)
    {
        var unchanged = existing is not null && existing.Text == text;
        var needed = readLimit > 0 && DmPrompts.Length(text) > readLimit;
        // The same text keeps a version that is pending or done while it is still needed, and an author-written one always (the
        // read limit may grow and shrink again as characters come and go; the author's work is not thrown away meanwhile).
        var keep = unchanged && (existing!.CondensedState == CondensedStates.Author
            || (needed && existing.CondensedState is CondensedStates.Pending or CondensedStates.Done));
        var state = needed ? CondensedStates.Pending : CondensedStates.None;
        var version = existing is null ? 1 : existing.Version + (keep || (unchanged && !needed) ? 0 : 1);
        if (existing is null)
        {
            await using var insert = connection.Command(
                """
                INSERT INTO actions (round_id, character_id, character_name, kind, text, created_at, updated_at, version, condensed_state)
                VALUES ($round, $character, $name, 'action', $text, $now, $now, 1, $state)
                RETURNING id
                """, transaction)
                .With("$round", roundId).With("$character", characterId).With("$name", name).With("$text", text)
                .With("$now", AdventureStore.Timestamp(now)).With("$state", state);
            var id = (long)(await insert.ExecuteScalarAsync(ct))!;
            return needed ? new CondenseChange(id, 1, Start: true) : null;
        }
        await using (var update = connection.Command(
            """
            UPDATE actions SET character_name = $name, text = $text, updated_at = $now, version = $version,
                condensed_state = CASE WHEN $keep THEN condensed_state ELSE $state END,
                condensed_text = CASE WHEN $keep THEN condensed_text END,
                condensed_error = CASE WHEN $keep THEN condensed_error END,
                condense_resumed = CASE WHEN $keep THEN condense_resumed ELSE 0 END
            WHERE id = $id
            """, transaction)
            .With("$id", existing.Id).With("$name", name).With("$text", text).With("$now", AdventureStore.Timestamp(now))
            .With("$version", version).With("$keep", keep).With("$state", state))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        if (keep)
        {
            return null;
        }
        return needed ? new CondenseChange(existing.Id, version, Start: true)
            : existing.CondensedState == CondensedStates.Pending ? new CondenseChange(existing.Id, version, Start: false) : null;
    }

    /// <summary>
    /// The author writes the condensed version of their action for round <paramref name="round"/> themselves while the round's player
    /// phase lasts: it becomes author-written and is never condensed again (until the full text is edited). Refused like a submit, and
    /// when the action has no condensed version (<see cref="PlayResult.NotCondensed"/>: it is read whole) or the text is longer than
    /// <paramref name="readLimit"/> (<see cref="PlayResult.CondensedTooLong"/>). Returns the action, whose condense job (if one is
    /// running) is to be stopped.
    /// </summary>
    public async Task<(PlayResult Result, long? ActionId)> SetCondensedAsync(long adventureId, long userId, int round, string text, int readLimit,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var refusal = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct);
        if (refusal != PlayResult.Done)
        {
            return (refusal, null);
        }
        long characterId;
        await using (var find = connection.Command("SELECT id FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        {
            if (await find.ExecuteScalarAsync(ct) is not long found)
            {
                return (PlayResult.NoCharacter, null);
            }
            characterId = found;
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is null || round < current.Round || (round == current.Round && current.Phase != Phases.Players))
        {
            return (PlayResult.DmTurnStarted, null);
        }
        if (round > current.Round)
        {
            return (PlayResult.InvalidRound, null);
        }
        if (await OwnActionAsync(connection, transaction, current.RoundId, characterId, ct) is not { CondensedState: not CondensedStates.None } action)
        {
            return (PlayResult.NotCondensed, null);
        }
        if (readLimit <= 0 || DmPrompts.Length(text) > readLimit)
        {
            return (PlayResult.CondensedTooLong, null);
        }
        await using (var update = connection.Command(
            "UPDATE actions SET condensed_state = 'author', condensed_text = $text, condensed_error = NULL WHERE id = $id", transaction)
            .With("$id", action.Id).With("$text", text))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, action.Id);
    }

    /// <summary>
    /// Records what a condense job made of version <paramref name="version"/> of an action: its condensed <paramref name="text"/>, or
    /// the <paramref name="error"/> it failed with. Nothing is recorded unless the action still has that version and still waits for
    /// condensing, so a result made from an earlier text, or one the author has already replaced with their own, is dropped. Allowed
    /// once after the round's DM turn has started, which waits for it. False when nothing was recorded.
    /// </summary>
    public async Task<bool> RecordCondensedAsync(long actionId, long version, string? text, string? error, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var update = connection.Command(
            """
            UPDATE actions SET condensed_state = CASE WHEN $text IS NULL THEN 'failed' ELSE 'done' END, condensed_text = $text,
                condensed_error = CASE WHEN $text IS NULL THEN $error END
            WHERE id = $id AND version = $version AND condensed_state = 'pending'
            """).With("$id", actionId).With("$version", version).With("$text", text).With("$error", error ?? TurnErrors.ServerError);
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Records that version <paramref name="version"/> of an action, still waiting for condensing, no longer needs a condensed version
    /// (the read limit grew past its length): the DM reads it whole, as if it had been saved now. False when nothing was recorded.
    /// </summary>
    public async Task<bool> DropCondensingAsync(long actionId, long version, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var update = connection.Command(
            """
            UPDATE actions SET condensed_state = 'none', condensed_text = NULL, condensed_error = NULL
            WHERE id = $id AND version = $version AND condensed_state = 'pending'
            """).With("$id", actionId).With("$version", version);
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Ends the waiting of a round whose DM turn has started: every action of it still waiting for condensing is recorded as failed
    /// with <paramref name="error"/>, so the DM reads its full text cut. Returns those actions, whose condense jobs are to be stopped.
    /// </summary>
    public async Task<List<long>> GiveUpCondensingAsync(long roundId, string error, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var update = connection.Command(
            "UPDATE actions SET condensed_state = 'failed', condensed_error = $error WHERE round_id = $round AND condensed_state = 'pending' RETURNING id")
            .With("$round", roundId).With("$error", error);
        var ids = new List<long>();
        await using var reader = await update.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    /// <summary>The round's actions as the DM's prompt reads them, with their condensed versions as they are now.</summary>
    public async Task<List<RevealedAction>> ActionsOfRoundAsync(long roundId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ActionsOfRoundAsync(connection, transaction, roundId, ct);
    }

    private static async Task<List<RevealedAction>> ActionsOfRoundAsync(SqliteConnection connection, SqliteTransaction transaction, long roundId,
        CancellationToken ct)
    {
        var actions = new List<RevealedAction>();
        await using var find = connection.Command(
            $"SELECT {RevealedColumns} FROM actions WHERE round_id = $round ORDER BY character_id IS NULL, character_id, id", transaction)
            .With("$round", roundId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            actions.Add(Revealed(reader, 0));
        }
        return actions;
    }

    /// <summary>
    /// The condensed versions of round <paramref name="round"/>'s actions, for everyone in the adventure once its DM turn has started
    /// (null before, or for a round that does not exist: until then an action and its condensed version stay with their author).
    /// </summary>
    public async Task<CondensedRoundResponse?> CondensedOfRoundAsync(long adventureId, int round, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        long roundId;
        await using (var find = connection.Command(
            """
            SELECT r.id FROM rounds r
            WHERE r.adventure_id = $id AND r.number = $number AND EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = r.id)
            """, transaction).With("$id", adventureId).With("$number", round))
        {
            if (await find.ExecuteScalarAsync(ct) is not long found)
            {
                return null;
            }
            roundId = found;
        }
        var actions = new List<CondensedActionView>();
        // What the DM read of each: as the newest attempt it wrote records it (an edit by the host reads nothing).
        await using (var find = connection.Command(
            """
            SELECT a.character_id, a.character_name, a.condensed_state, a.condensed_text, a.condensed_error,
                   (SELECT rd.reading FROM dm_turn_reads rd JOIN dm_turns d ON d.id = rd.dm_turn_id
                    WHERE rd.action_id = a.id AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1)
            FROM actions a
            WHERE a.round_id = $round AND a.condensed_state <> 'none'
            ORDER BY a.character_id IS NULL, a.character_id, a.id
            """, transaction).With("$round", roundId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                actions.Add(new CondensedActionView(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    reader.GetNullableString(3), reader.GetNullableString(4), reader.GetNullableString(5)));
            }
        }
        return new CondensedRoundResponse(round, actions);
    }

    /// <summary>A condense job cut short by a server stop that can run once more: the action is still in an open player phase.</summary>
    public sealed record ResumableCondensing(long AdventureId, int Round, long ActionId, long Version, string CharacterName, string Text);

    /// <summary>
    /// At startup: condense jobs that were running when the server stopped are gone with the process. Those of actions still in an
    /// open player phase of an Active or Paused adventure, not resumed before, are returned to be started once more (and marked as
    /// resumed, so a job that a stop cuts short again is not resumed again); every other one is recorded as failed
    /// (<see cref="TurnErrors.Interrupted"/>), so nothing waits for it, and saving the action again condenses it anew. Returns how many
    /// failed, and the ones to resume. Runs before the server takes requests.
    /// </summary>
    public async Task<(int Failed, List<ResumableCondensing> Resume)> RecoverCondensingAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        int failed;
        await using (var update = connection.Command(
            """
            UPDATE actions SET condensed_state = 'failed', condensed_error = $error
            WHERE condensed_state = 'pending' AND (condense_resumed = 1
                OR EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = actions.round_id)
                OR (SELECT a.state FROM rounds r JOIN adventures a ON a.id = r.adventure_id WHERE r.id = actions.round_id) NOT IN ('active', 'paused'))
            """, transaction).With("$error", TurnErrors.Interrupted))
        {
            failed = await update.ExecuteNonQueryAsync(ct);
        }
        var resume = new List<ResumableCondensing>();
        await using (var update = connection.Command(
            """
            UPDATE actions SET condense_resumed = 1 WHERE condensed_state = 'pending'
            RETURNING (SELECT adventure_id FROM rounds WHERE id = round_id), (SELECT number FROM rounds WHERE id = round_id), id, version,
                character_name, text
            """, transaction))
        await using (var reader = await update.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                resume.Add(new ResumableCondensing(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4),
                    reader.GetString(5)));
            }
        }
        await transaction.CommitAsync(ct);
        return (failed, resume);
    }

    /// <summary>
    /// The host starts the DM turn of round <paramref name="round"/> now: from the player phase (characters without an action are
    /// holding back), or again after its newest attempt failed, as a new attempt. Starting it from the player phase closes the edit
    /// window of the DM turn before it if no action did (<see cref="TurnFinal"/>). Refused unless the adventure is Active, while the
    /// turn is being written or the one before it regenerated, and for any round but the newest (a stale page must not start a round
    /// nobody could act in yet).
    /// </summary>
    public async Task<(PlayResult Result, List<FeedEvent> Events, TurnStart? Start, TurnFinal? Final)> ForceTurnAsync(long adventureId, int round,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var events = new List<FeedEvent>();
        var refusal = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct);
        if (refusal != PlayResult.Done)
        {
            return (refusal, events, null, null);
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is not null && round > current.Round)
        {
            return (PlayResult.InvalidRound, events, null, null);
        }
        if (current is { Phase: Phases.Regenerating } && round == current.Round)
        {
            return (PlayResult.Regenerating, events, null, null);
        }
        if (current is not { Phase: Phases.Players or Phases.Failed } || round != current.Round)
        {
            return (PlayResult.DmTurnStarted, events, null, null);
        }
        TurnFinal? final = null;
        if (current.Phase == Phases.Players)
        {
            (final, var closed) = await TurnStore.CloseEditWindowAsync(connection, transaction, adventureId, hooks.Names, now, ct);
            if (closed is not null)
            {
                events.Add(closed);
            }
        }
        var (start, appended) = await StartTurnAsync(connection, transaction, adventureId, current, forced: true, now, ct);
        events.Add(appended);
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, events, start, final);
    }

    /// <summary>
    /// The turn deadline of round <paramref name="roundId"/> has passed (#12): if anyone has acted, its DM turn starts as if the host forced it
    /// (characters without an action hold back), closing the edit window of the turn before if no action did (<see cref="TurnFinal"/>). If
    /// nobody has acted, no turn starts (an unattended adventure must not write turn after turn): the round is marked, and a
    /// <see cref="TurnEventTypes.TurnDeadlinePassed"/> event tells the host, once; the round's first action then starts the turn. Nothing (no
    /// events, no start) unless the adventure is Active and that round is still the newest, in its player phase: the turn started meanwhile,
    /// or the round changed. The caller checked that the deadline has passed, in the same command.
    /// </summary>
    public async Task<(List<FeedEvent> Events, TurnStart? Start, TurnFinal? Final)> StartAtDeadlineAsync(long adventureId, long roundId,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct) != PlayResult.Done
            || await CurrentAsync(connection, transaction, adventureId, ct) is not { Phase: Phases.Players } current
            || current.RoundId != roundId)
        {
            return ([], null, null);
        }
        var events = new List<FeedEvent>();
        bool acted;
        await using (var any = connection.Command("SELECT EXISTS (SELECT 1 FROM actions WHERE round_id = $round AND kind = 'action')", transaction)
            .With("$round", roundId))
        {
            acted = (long)(await any.ExecuteScalarAsync(ct))! != 0;
        }
        if (!acted)
        {
            await using var mark = connection.Command(
                "UPDATE rounds SET deadline_passed_at = $now WHERE id = $round AND deadline_passed_at IS NULL", transaction)
                .With("$round", roundId).With("$now", AdventureStore.Timestamp(now));
            if (await mark.ExecuteNonQueryAsync(ct) > 0)
            {
                var notice = JsonSerializer.Serialize(new TurnDeadlinePassedEvent(roundId, current.Round, now), AppJsonContext.Default.TurnDeadlinePassedEvent);
                events.Add(await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.TurnDeadlinePassed, notice, now, null, ct));
            }
            await transaction.CommitAsync(ct);
            return (events, null, null);
        }
        var (final, closed) = await TurnStore.CloseEditWindowAsync(connection, transaction, adventureId, hooks.Names, now, ct);
        if (closed is not null)
        {
            events.Add(closed);
        }
        var (start, appended) = await StartTurnAsync(connection, transaction, adventureId, current, forced: true, now, ct, deadline: true);
        events.Add(appended);
        await transaction.CommitAsync(ct);
        return (events, start, final);
    }

    /// <summary>
    /// The latest DM turn's edit window as the viewer sees it; the host also gets its tag lines (what applies once it is final), the tags that
    /// name no character with a player (they will apply to nobody), and whether its tags could not all be read (ADR-0019).
    /// </summary>
    private static EditWindowView WindowView(TurnStore.LatestTurn latest, bool isHost)
    {
        if (!isHost)
        {
            return new EditWindowView(latest.Round, latest.Attempt, latest.Kind);
        }
        var tags = TurnStore.ReadMechanics(latest.Mechanics);
        var unresolved = tags.Where(t => t.CharacterId is null).ToList();
        return new EditWindowView(latest.Round, latest.Attempt, latest.Kind, tags.Count > 0 ? MechanicalTags.Format(tags) : null, latest.MechanicsError,
            unresolved.Count > 0 ? MechanicalTags.Format(unresolved) : null);
    }

    /// <summary>The adventure's newest round as <paramref name="userId"/> sees it (see <see cref="RoundResponse"/>).</summary>
    public async Task<RoundResponse> ViewAsync(long adventureId, long userId, int actionMaxLength, bool isHost, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var finished = await RefuseUnlessActiveAsync(connection, transaction, adventureId, ct) == PlayResult.Finished;
        long? myCharacterId = null;
        var myCharacterDead = false;
        var myCharacterDown = false;
        await using (var mine = connection.Command("SELECT id, dead, hp FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        await using (var reader = await mine.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                myCharacterId = reader.GetInt64(0);
                myCharacterDead = reader.GetBoolean(1);
                myCharacterDown = !myCharacterDead && reader.GetInt32(2) <= 0;
            }
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is null)
        {
            return new RoundResponse(null, null, Phases.None, null, [], myCharacterId, null, actionMaxLength, MyCharacterDead: myCharacterDead,
                MyCharacterDown: myCharacterDown);
        }
        // Only the host sees the tags the turn will apply once final (ADR-0019), and whether they could not be read.
        var editWindow = !finished && await TurnStore.LatestTurnAsync(connection, transaction, adventureId, ct) is { Final: false } latest
            ? WindowView(latest, isHost)
            : null;
        // During the player phase: who acts in it now. Afterwards: the round's actions as recorded when its DM turn started.
        await using var list = connection.Command(current.Phase is Phases.Players or Phases.Regenerating
            ? """
              SELECT c.id, c.name, u.username, EXISTS (SELECT 1 FROM actions a WHERE a.round_id = $round AND a.character_id = c.id), c.dead,
                     c.dead = 0 AND c.hp <= 0
              FROM characters c JOIN users u ON u.id = c.user_id
              WHERE c.adventure_id = $id
              ORDER BY c.id
              """
            : """
              SELECT a.character_id, a.character_name, u.username, a.kind = 'action', COALESCE(c.dead, 0), COALESCE(c.dead = 0 AND c.hp <= 0, 0)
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
                    reader.GetInt64(3) != 0, reader.GetBoolean(4), reader.GetBoolean(5)));
            }
        }
        OwnAction? own = null;
        if (myCharacterId is { } character)
        {
            await using var find = connection.Command(
                """
                SELECT text, updated_at, condensed_state, condensed_text, condensed_error FROM actions
                WHERE round_id = $round AND character_id = $character AND kind = 'action'
                """, transaction)
                .With("$round", current.RoundId).With("$character", character);
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var condensed = reader.GetString(2) is var state && state != CondensedStates.None
                    ? new CondensedAction(state, reader.GetNullableString(3), reader.GetNullableString(4))
                    : null;
                own = new OwnAction(reader.GetString(0), AdventureStore.ParseTime(reader.GetString(1)), condensed);
            }
        }
        // The viewer's own check requests and rolls only: the others' stay private until the DM turn starts reveals them.
        var myChecks = myCharacterId is { } me && !finished
            ? (await ChecksOfRoundAsync(connection, transaction, adventureId, current.RoundId, current.Round, ct)).Where(c => c.CharacterId == me)
                .Select(c => c.View).ToList()
            : [];
        return new RoundResponse(current.RoundId, current.Round, finished ? Phases.Finished : current.Phase, current.Error, characters,
            myCharacterId, own, actionMaxLength, EditWindow: editWindow, MyCharacterDead: myCharacterDead, MyChecks: myChecks.Count > 0 ? myChecks : null,
            MyCharacterDown: myCharacterDown);
    }

    /// <summary>
    /// The check requests of round <paramref name="round"/> with their rolls (#13): the check tags of the round before's current turn (its
    /// newest done attempt, final once anyone rolled) that name a character with a player and an attribute of its sheet, numbered by their
    /// place among the turn's check tags. Others (an NPC, a typo, an attribute no sheet has) are no check request.
    /// </summary>
    internal static async Task<List<RoundCheck>> ChecksOfRoundAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        long roundId, int round, CancellationToken ct)
    {
        if (round == 0)
        {
            return [];
        }
        long turnId;
        string mechanics;
        await using (var find = connection.Command(
            """
            SELECT d.id, d.mechanics FROM rounds p JOIN dm_turns d ON d.round_id = p.id AND d.status = 'done'
            WHERE p.adventure_id = $id AND p.number = $previous ORDER BY d.attempt DESC LIMIT 1
            """, transaction).With("$id", adventureId).With("$previous", round - 1))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return [];
            }
            turnId = reader.GetInt64(0);
            mechanics = reader.GetString(1);
        }
        var requests = TurnStore.ReadMechanics(mechanics).Where(t => t.Kind == MechanicalTagKinds.Check).ToList();
        if (requests.Count == 0)
        {
            return [];
        }
        var characters = await MechanicsCharacter.ListAsync(connection, transaction, adventureId, ct);
        var rolls = new Dictionary<int, RollView>();
        await using (var find = connection.Command("SELECT check_index, die, modifier, total, success FROM rolls WHERE round_id = $round AND dm_turn_id = $turn",
            transaction).With("$round", roundId).With("$turn", turnId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rolls[reader.GetInt32(0)] = new RollView(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetBoolean(4));
            }
        }
        var checks = new List<RoundCheck>();
        for (var index = 0; index < requests.Count; index++)
        {
            var request = requests[index];
            if (characters.Find(c => c.Id == request.CharacterId) is { } character && character.Attribute(request.Attribute!) is { } attribute)
            {
                checks.Add(new RoundCheck(index, turnId, character.Id, character.Name, attribute.Name, attribute.Value, request.Difficulty!.Value,
                    rolls.GetValueOrDefault(index), character.Dead ? CheckUnable.Dead : character.Hp <= 0 ? CheckUnable.Down : null));
            }
        }
        return checks;
    }

    /// <summary>The check requests of a round with their rolls, as the DM reads them (a regeneration reads them as recorded).</summary>
    public async Task<List<CheckOutcome>> CheckOutcomesAsync(long adventureId, long roundId, int round, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return [.. (await ChecksOfRoundAsync(connection, transaction, adventureId, roundId, round, ct)).Select(c => c.Outcome)];
    }

    /// <summary>The check requests of round <paramref name="round"/> with their rolls so far (none for a round that has not begun).</summary>
    public async Task<List<CheckOutcome>> CheckOutcomesAsync(long adventureId, int round, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using var find = connection.Command("SELECT id FROM rounds WHERE adventure_id = $id AND number = $round", transaction)
            .With("$id", adventureId).With("$round", round);
        return await find.ExecuteScalarAsync(ct) is long roundId
            ? [.. (await ChecksOfRoundAsync(connection, transaction, adventureId, roundId, round, ct)).Select(c => c.Outcome)]
            : [];
    }

    /// <summary>
    /// The user's character rolls for check request <paramref name="check"/> of round <paramref name="round"/> (#13): d20 from
    /// <paramref name="dice"/> plus the attribute's modifier against the difficulty, stored with the round (the character's action) and seen
    /// only by its player until the DM turn starts. A roll starts the character's part of the round, so like the first action it closes the edit
    /// window of the turn before, which becomes final (<see cref="TurnFinal"/>) and cannot change the request any more. Refused like a submit,
    /// for a check request that does not ask this character (<see cref="PlayResult.NoCheck"/>) and for one rolled already
    /// (<see cref="PlayResult.AlreadyRolled"/>).
    /// </summary>
    public async Task<(PlayResult Result, List<FeedEvent> Events, TurnFinal? Final)> RollAsync(long adventureId, long userId, int round, string check,
        IDice dice, DateTimeOffset now, CancellationToken ct = default)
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
        await using (var find = connection.Command("SELECT id, dead, hp FROM characters WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (PlayResult.NoCharacter, events, null);
            }
            if (OutOfAction(reader.GetBoolean(1), reader.GetInt32(2)) is { } outOfAction)
            {
                return (outOfAction, events, null);
            }
            characterId = reader.GetInt64(0);
        }
        var current = await CurrentAsync(connection, transaction, adventureId, ct);
        if (current is not null && round == current.Round && current.Phase == Phases.Regenerating)
        {
            return (PlayResult.Regenerating, events, null);
        }
        if (current is null || round < current.Round || (round == current.Round && current.Phase != Phases.Players))
        {
            return (PlayResult.DmTurnStarted, events, null);
        }
        if (round > current.Round)
        {
            return (PlayResult.InvalidRound, events, null);
        }
        if ((await ChecksOfRoundAsync(connection, transaction, adventureId, current.RoundId, current.Round, ct))
            .Find(c => c.Id == check && c.CharacterId == characterId) is not { } request)
        {
            return (PlayResult.NoCheck, events, null);
        }
        if (request.Roll is not null)
        {
            return (PlayResult.AlreadyRolled, events, null);
        }
        var (final, closed) = await TurnStore.CloseEditWindowAsync(connection, transaction, adventureId, hooks.Names, now, ct);
        if (closed is not null)
        {
            events.Add(closed);
        }
        var die = dice.D20();
        var total = die + request.Modifier;
        await using (var insert = connection.Command(
            """
            INSERT INTO rolls (round_id, dm_turn_id, check_index, character_id, character_name, attribute, difficulty, modifier, die, total, success, rolled_at)
            VALUES ($round, $turn, $index, $character, $name, $attribute, $difficulty, $modifier, $die, $total, $success, $now)
            """, transaction)
            .With("$round", current.RoundId).With("$turn", request.DmTurnId).With("$index", request.Index).With("$character", characterId)
            .With("$name", request.CharacterName).With("$attribute", request.Attribute).With("$difficulty", request.Difficulty)
            .With("$modifier", request.Modifier).With("$die", die).With("$total", total).With("$success", total >= request.Difficulty)
            .With("$now", AdventureStore.Timestamp(now)))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (PlayResult.Done, events, final);
    }

    /// <summary>
    /// The rounds before <paramref name="beforeRound"/> whose DM turn is stored, newest first until their narrations together pass
    /// <paramref name="maxChars"/>, returned oldest first with their actions. The prompt trims them further (DmPrompts.Turn).
    /// </summary>
    /// <summary>
    /// The names of who acted or held back in rounds <paramref name="from"/> to before <paramref name="before"/>, as the DM's prompt shows those rounds
    /// (characters who have left since included); the read limit counts their floors (<see cref="DmPrompts.PastActors"/>).
    /// </summary>
    public async Task<List<string>> ActorsAsync(long adventureId, int from, int before, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT DISTINCT a.character_name FROM actions a JOIN rounds r ON r.id = a.round_id
            WHERE r.adventure_id = $id AND r.number >= $from AND r.number < $before ORDER BY a.character_name
            """).With("$id", adventureId).With("$from", from).With("$before", before);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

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
            SELECT r.number, a.character_id, a.character_name, a.kind, a.text, a.condensed_state, a.condensed_text, a.id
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

    internal static async Task<Current?> CurrentAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        // A round without an attempt waits while the DM turn before it is regenerated (a pending attempt there, ADR-0017).
        await using var command = connection.Command(
            """
            SELECT r.id, r.number, d.status, d.error,
                   EXISTS (SELECT 1 FROM rounds p JOIN dm_turns pd ON pd.round_id = p.id
                           WHERE p.adventure_id = r.adventure_id AND p.number = r.number - 1 AND pd.status = 'pending')
            FROM rounds r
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
            null when reader.GetBoolean(4) => Phases.Regenerating,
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
        long adventureId, Current current, bool forced, DateTimeOffset now, CancellationToken ct, bool deadline = false)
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
        var job = await TurnStore.NewAttemptAsync(connection, transaction, adventureId, current.Round, now, AttemptKinds.Generated, autoRetry: false, ct);
        var actions = await ActionsOfRoundAsync(connection, transaction, current.RoundId, ct);
        // The round's rolls are revealed with its actions (#13); a check nobody rolled for stays unrolled, and the DM is told so.
        var checks = await ChecksOfRoundAsync(connection, transaction, adventureId, current.RoundId, current.Round, ct);
        var data = JsonSerializer.Serialize(new DmTurnStartedEvent(job.RoundId, job.Round, job.Attempt, forced, actions, now,
            checks.Count > 0 ? [.. checks.Select(c => c.Revealed)] : null, deadline), AppJsonContext.Default.DmTurnStartedEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.DmTurnStarted, data, now, null, ct);
        return (new TurnStart(job, actions, [.. checks.Select(c => c.Outcome)]), appended);
    }

    /// <summary>An action read from the columns of <see cref="RevealedColumns"/>, starting at <paramref name="first"/>.</summary>
    private static RevealedAction Revealed(SqliteDataReader reader, int first)
    {
        var state = reader.GetString(first + 4);
        return new RevealedAction(reader.IsDBNull(first) ? null : reader.GetInt64(first), reader.GetString(first + 1),
            reader.GetString(first + 2) == "holding_back", reader.GetString(first + 3), state != CondensedStates.None)
        {
            CondensedText = reader.GetNullableString(first + 5),
            CondensedByAuthor = state == CondensedStates.Author,
            CondensePending = state == CondensedStates.Pending,
            ActionId = reader.GetInt64(first + 6),
        };
    }
}
