using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>One attempt at a round's DM turn waiting to be written, and the live key its streamed text goes under.</summary>
public sealed record TurnJob(long AdventureId, long DmTurnId, long RoundId, int Round, int Attempt)
{
    /// <summary>A fresh key per attempt (ADR-0013): streams skip live text of keys whose final event they already have.</summary>
    public string LiveKey => LiveKeyFor(RoundId, Attempt);

    public static string LiveKeyFor(long roundId, int attempt) => FormattableString.Invariant($"turn:{roundId}:{attempt}");
}

/// <summary>
/// What a start sets in motion: either the campaign bible's generation <see cref="BibleGeneration"/> (then the opening), or, when a
/// finished bible from an earlier start is kept, the <see cref="Opening"/> attempt straight away, written from <see cref="Bible"/>.
/// <see cref="Characters"/> are the characters with a player, whom the prompts show as player characters.
/// </summary>
public sealed record StartPlan(long ProviderId, IReadOnlyList<Character> Characters, long BibleGeneration, TurnJob? Opening, string Bible);

/// <summary>
/// Reads and writes the campaign bible and the event log of rounds and DM turns (ADR-0001), together with the feed events that
/// announce the changes (ADR-0013): each write and its feed event commit in one transaction; the caller publishes the returned
/// event after the commit.
/// </summary>
public sealed class TurnStore(Db db)
{
    public enum StartResult { Started, NotFound, NotInSetup, Finished, NoProvider, NoCharacters, AttributesNeedUpdating }

    /// <summary>
    /// Moves the adventure from Setup to Active. A finished campaign bible from an earlier start (the opening failed) is kept,
    /// with the host's edits, and round 0 gets a new attempt at once; otherwise a new bible generation is marked pending. Refused
    /// without a provider, without a character that has a player, or while such a character's attribute values need updating; all
    /// checked in the same write transaction.
    /// </summary>
    public async Task<(StartResult Result, StartPlan? Plan, FeedEvent? Event)> StartAsync(long adventureId, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        string? state;
        long? providerId;
        await using (var find = connection.Command("SELECT state, provider_id FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (StartResult.NotFound, null, null);
            }
            state = reader.GetString(0);
            providerId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        var characters = await CharacterStore.ListAsync(connection, transaction, adventureId, ct);
        var refusal = AdventureText.ParseState(state) switch
        {
            AdventureState.Finished => StartResult.Finished,
            not AdventureState.Setup => StartResult.NotInSetup,
            _ when providerId is null => StartResult.NoProvider,
            _ when !characters.Exists(c => c.UserId is not null) => StartResult.NoCharacters,
            _ => StartResult.Started,
        };
        if (refusal == StartResult.Started && !await CharacterStore.AllCharactersValidAsync(connection, transaction, adventureId, ct))
        {
            refusal = StartResult.AttributesNeedUpdating;
        }
        if (refusal != StartResult.Started || providerId is not { } provider)
        {
            return (refusal, null, null);
        }
        await SetStateAsync(connection, transaction, adventureId, AdventureState.Active, ct);
        string? kept = null;
        await using (var find = connection.Command("SELECT text FROM campaign_bibles WHERE adventure_id = $id AND status = 'done'", transaction)
            .With("$id", adventureId))
        {
            kept = await find.ExecuteScalarAsync(ct) as string;
        }
        long generation = 0;
        TurnJob? opening = null;
        if (kept is null)
        {
            await using var bible = connection.Command(
                """
                INSERT INTO campaign_bibles (adventure_id, generation, status, text, error, updated_at, edited_at)
                VALUES ($id, 1, 'pending', '', NULL, $now, NULL)
                ON CONFLICT (adventure_id) DO UPDATE SET generation = generation + 1, status = 'pending', text = '', error = NULL,
                    updated_at = $now, edited_at = NULL
                RETURNING generation
                """, transaction).With("$id", adventureId).With("$now", AdventureStore.Timestamp(now));
            generation = (long)(await bible.ExecuteScalarAsync(ct))!;
        }
        else
        {
            opening = await NewAttemptAsync(connection, transaction, adventureId, 0, now, ct);
        }
        var appended = await AppendStateAsync(connection, transaction, adventureId, new AdventureStateEvent("active", now), null, ct);
        await transaction.CommitAsync(ct);
        // Characters whose player was deleted stay in the story (#14 writes them out) but are nobody's to play.
        var players = characters.Where(c => c.UserId is not null).ToList();
        return (StartResult.Started, new StartPlan(provider, players, generation, opening, kept ?? string.Empty), appended);
    }

    /// <summary>
    /// Stores generation <paramref name="generation"/> of the campaign bible and, unless the adventure has finished meanwhile, opens
    /// round 0 with a new attempt at its DM turn, which it returns. Null when there is nothing to write: the adventure is gone,
    /// finished, or that generation is no longer the one pending.
    /// </summary>
    public async Task<TurnJob?> RecordBibleAsync(long adventureId, long generation, string text, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var update = connection.Command(
            """
            UPDATE campaign_bibles SET status = 'done', text = $text, error = NULL, updated_at = $now
            WHERE adventure_id = $id AND generation = $generation AND status = 'pending'
            """, transaction).With("$id", adventureId).With("$generation", generation).With("$text", text).With("$now", AdventureStore.Timestamp(now)))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                return null;
            }
        }
        var opening = await StateAsync(connection, transaction, adventureId, ct) is AdventureState.Active or AdventureState.Paused
            ? await NewAttemptAsync(connection, transaction, adventureId, 0, now, ct)
            : null;
        await transaction.CommitAsync(ct);
        return opening;
    }

    /// <summary>
    /// Records that the start failed: the opening attempt <paramref name="opening"/>, or else bible generation
    /// <paramref name="bibleGeneration"/> (any pending one if null). If the adventure is still under way, it returns to Setup so the
    /// host can fix the cause and start again. The returned event names the opening's live text, which ends it everywhere.
    /// </summary>
    public async Task<FeedEvent?> FailStartAsync(long adventureId, string error, TurnJob? opening, long? bibleGeneration, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var stage = opening is null ? StartStages.Bible : StartStages.Opening;
        var changed = opening is null
            ? await FailBibleAsync(connection, transaction, adventureId, bibleGeneration, error, now, ct)
            : await FailAttemptAsync(connection, transaction, opening.DmTurnId, error, now, ct);
        FeedEvent? appended = null;
        if (changed && await StateAsync(connection, transaction, adventureId, ct) is AdventureState.Active or AdventureState.Paused)
        {
            await SetStateAsync(connection, transaction, adventureId, AdventureState.Setup, ct);
            appended = await AppendStateAsync(connection, transaction, adventureId,
                new AdventureStateEvent("setup", now, new StartFailure(stage, error)), opening?.LiveKey, ct);
        }
        await transaction.CommitAsync(ct);
        return appended;
    }

    /// <summary>
    /// Stores a finished DM turn verbatim and appends its feed event, which ends the attempt's live text, and opens the next round's
    /// player phase (ADR-0015). If the adventure finished meanwhile, the turn is not shown: the attempt is recorded as failed
    /// (<c>adventure_finished</c>) and null returned.
    /// </summary>
    public async Task<FeedEvent?> RecordTurnAsync(TurnJob job, string text, TokenUsage? usage, string? finishReason, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var state = await StateAsync(connection, transaction, job.AdventureId, ct);
        if (state is null)
        {
            return null;
        }
        if (state == AdventureState.Finished)
        {
            await FailAttemptAsync(connection, transaction, job.DmTurnId, AdventureErrors.AdventureFinished, now, ct);
            await transaction.CommitAsync(ct);
            return null;
        }
        await using (var update = connection.Command(
            """
            UPDATE dm_turns SET status = 'done', text = $text, prompt_tokens = $prompt, completion_tokens = $completion,
                finish_reason = $finish, finished_at = $now
            WHERE id = $id AND status = 'pending'
            """, transaction)
            .With("$id", job.DmTurnId)
            .With("$text", text)
            .With("$finish", finishReason)
            .With("$prompt", usage?.PromptTokens)
            .With("$completion", usage?.CompletionTokens)
            .With("$now", AdventureStore.Timestamp(now)))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                return null;
            }
        }
        // The next round's row is its player phase opening (a later round already open, e.g. after a regenerate, #10, stays).
        await using (var next = connection.Command(
            "INSERT INTO rounds (adventure_id, number, created_at) VALUES ($id, $next, $now) ON CONFLICT (adventure_id, number) DO NOTHING",
            transaction).With("$id", job.AdventureId).With("$next", job.Round + 1).With("$now", AdventureStore.Timestamp(now)))
        {
            await next.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new DmTurnEvent(job.RoundId, job.Round, job.Attempt, text, now), AppJsonContext.Default.DmTurnEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, job.AdventureId, TurnEventTypes.DmTurn, data, now, job.LiveKey, ct);
        await transaction.CommitAsync(ct);
        return appended;
    }

    /// <summary>
    /// Records that an attempt at a round's DM turn (round 1 on) failed with <paramref name="error"/> and appends a
    /// <see cref="TurnEventTypes.DmTurnFailed"/> event, which ends its live text everywhere. The round's actions stay final; the host
    /// can start its DM turn again (ADR-0015). Null when the attempt was already settled (e.g. dropped by a finish).
    /// </summary>
    public async Task<FeedEvent?> FailTurnAsync(TurnJob job, string error, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var appended = await FailTurnAsync(connection, transaction, job, error, now, ct);
        await transaction.CommitAsync(ct);
        return appended;
    }

    private static async Task<FeedEvent?> FailTurnAsync(SqliteConnection connection, SqliteTransaction transaction, TurnJob job, string error,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!await FailAttemptAsync(connection, transaction, job.DmTurnId, error, now, ct))
        {
            return null;
        }
        var data = JsonSerializer.Serialize(new DmTurnFailedEvent(job.RoundId, job.Round, job.Attempt, error, now), AppJsonContext.Default.DmTurnFailedEvent);
        return await FeedStore.AppendAsync(connection, transaction, job.AdventureId, TurnEventTypes.DmTurnFailed, data, now, job.LiveKey, ct);
    }

    public enum ChangeResult { Changed, NotFound, WrongState, Finished }

    /// <summary>Moves the adventure from one of <paramref name="from"/> to <paramref name="to"/> and announces it on the feed.</summary>
    public async Task<(ChangeResult Result, FeedEvent? Event)> ChangeStateAsync(long adventureId, AdventureState[] from, AdventureState to,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var state = await StateAsync(connection, transaction, adventureId, ct);
        if (state is not { } current)
        {
            return (ChangeResult.NotFound, null);
        }
        if (!from.Contains(current))
        {
            return (current == AdventureState.Finished ? ChangeResult.Finished : ChangeResult.WrongState, null);
        }
        await SetStateAsync(connection, transaction, adventureId, to, ct);
        string? liveKey = null;
        if (to == AdventureState.Finished)
        {
            // A finished adventure takes no one in: waiting join requests could never be approved.
            await using (var requests = connection.Command("DELETE FROM join_requests WHERE adventure_id = $id", transaction).With("$id", adventureId))
            {
                await requests.ExecuteNonQueryAsync(ct);
            }
            // The bible or a DM turn still being written is dropped: the runner's work is cancelled after the commit and records
            // nothing, so the finish records it here, and its event ends the turn's live text.
            await FailBibleAsync(connection, transaction, adventureId, null, AdventureErrors.AdventureFinished, now, ct);
            await using var writing = connection.Command(
                """
                SELECT r.id, d.attempt FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                WHERE r.adventure_id = $id AND d.status = 'pending' ORDER BY d.id DESC LIMIT 1
                """, transaction).With("$id", adventureId);
            await using (var reader = await writing.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    liveKey = TurnJob.LiveKeyFor(reader.GetInt64(0), reader.GetInt32(1));
                }
            }
            await using var drop = connection.Command(
                """
                UPDATE dm_turns SET status = 'failed', error = $error, finished_at = $now
                WHERE status = 'pending' AND round_id IN (SELECT id FROM rounds WHERE adventure_id = $id)
                """, transaction).With("$id", adventureId).With("$error", AdventureErrors.AdventureFinished).With("$now", AdventureStore.Timestamp(now));
            await drop.ExecuteNonQueryAsync(ct);
            // Condensing still under way is cancelled after the commit too, and records nothing (ADR-0016).
            await using var uncondensed = connection.Command(
                """
                UPDATE actions SET condensed_state = 'failed', condensed_error = $error
                WHERE condensed_state = 'pending' AND round_id IN (SELECT id FROM rounds WHERE adventure_id = $id)
                """, transaction).With("$id", adventureId).With("$error", AdventureErrors.AdventureFinished);
            await uncondensed.ExecuteNonQueryAsync(ct);
        }
        var appended = await AppendStateAsync(connection, transaction, adventureId, new AdventureStateEvent(to.ToDb(), now), liveKey, ct);
        await transaction.CommitAsync(ct);
        return (ChangeResult.Changed, appended);
    }

    /// <summary>The campaign bible, or null before the adventure was first started.</summary>
    public async Task<BibleResponse?> GetBibleAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT status, text, error, edited_at FROM campaign_bibles WHERE adventure_id = $id")
            .With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new BibleResponse(reader.GetString(0), reader.GetString(1), reader.GetNullableString(2),
                reader.IsDBNull(3) ? null : AdventureStore.ParseTime(reader.GetString(3)))
            : null;
    }

    public enum BibleResult { Saved, NotFound, NotReady, Finished }

    /// <summary>Replaces the text of a generated campaign bible with the host's; not once the adventure is finished.</summary>
    public async Task<BibleResult> UpdateBibleAsync(long adventureId, string text, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var state = await StateAsync(connection, transaction, adventureId, ct);
        if (state is null)
        {
            return BibleResult.NotFound;
        }
        if (state == AdventureState.Finished)
        {
            return BibleResult.Finished;
        }
        await using (var update = connection.Command(
            "UPDATE campaign_bibles SET text = $text, edited_at = $now, updated_at = $now WHERE adventure_id = $id AND status = 'done'", transaction)
            .With("$id", adventureId).With("$text", text).With("$now", AdventureStore.Timestamp(now)))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                return BibleResult.NotReady;
            }
        }
        await transaction.CommitAsync(ct);
        return BibleResult.Saved;
    }

    /// <summary>
    /// Why the adventure's last start failed, while it is back in Setup because of it: its bible failed, or the newest attempt at
    /// its opening did (a new start always generates a new bible, so a failed bible is the newest failure).
    /// </summary>
    public async Task<StartFailure?> StartFailureAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT CASE WHEN b.status = 'failed' THEN 'bible' ELSE 'opening' END,
                   CASE WHEN b.status = 'failed' THEN b.error ELSE
                       (SELECT d.error FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                        WHERE r.adventure_id = a.id AND r.number = 0 ORDER BY d.attempt DESC LIMIT 1) END
            FROM adventures a JOIN campaign_bibles b ON b.adventure_id = a.id
            WHERE a.id = $id AND a.state = 'setup'
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(1) ? new StartFailure(reader.GetString(0), reader.GetString(1)) : null;
    }

    /// <summary>
    /// At startup: work that was under way when the server stopped (a bible or a DM turn being generated) is gone with the process.
    /// Records it as failed (<see cref="TurnErrors.Interrupted"/>) and returns adventures whose start it interrupted to Setup, so
    /// nothing waits forever. Runs before the server takes requests, so no command runs at the same time and no stream is open.
    /// </summary>
    public async Task<int> RecoverInterruptedAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var bibles = new List<long>();
        await using (var find = connection.Command("SELECT adventure_id FROM campaign_bibles WHERE status = 'pending' ORDER BY adventure_id"))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                bibles.Add(reader.GetInt64(0));
            }
        }
        var turns = new List<TurnJob>();
        await using (var find = connection.Command(
            """
            SELECT r.adventure_id, d.id, r.id, r.number, d.attempt FROM dm_turns d JOIN rounds r ON r.id = d.round_id
            WHERE d.status = 'pending' ORDER BY d.id
            """))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                turns.Add(new TurnJob(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4)));
            }
        }
        await connection.CloseAsync();
        foreach (var adventureId in bibles)
        {
            await FailStartAsync(adventureId, TurnErrors.Interrupted, null, null, now, ct);
        }
        foreach (var turn in turns)
        {
            if (turn.Round == 0)
            {
                await FailStartAsync(turn.AdventureId, TurnErrors.Interrupted, turn, null, now, ct);
                continue;
            }
            // A later round's turn fails like any other: everyone sees it, and the host can start it again (ADR-0015).
            await FailTurnAsync(turn, TurnErrors.Interrupted, now, ct);
        }
        return bibles.Count + turns.Count;
    }

    /// <summary>Opens round <paramref name="round"/> if needed and adds a pending attempt at its DM turn.</summary>
    internal static async Task<TurnJob> NewAttemptAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        DateTimeOffset now, CancellationToken ct)
    {
        long roundId;
        await using (var insert = connection.Command(
            """
            INSERT INTO rounds (adventure_id, number, created_at) VALUES ($id, $round, $now) ON CONFLICT (adventure_id, number) DO NOTHING;
            SELECT id FROM rounds WHERE adventure_id = $id AND number = $round;
            """, transaction).With("$id", adventureId).With("$round", round).With("$now", AdventureStore.Timestamp(now)))
        {
            roundId = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        await using var attempt = connection.Command(
            """
            INSERT INTO dm_turns (round_id, attempt, status, created_at)
            SELECT $round, COALESCE(MAX(attempt), 0) + 1, 'pending', $now FROM dm_turns WHERE round_id = $round
            RETURNING id, attempt
            """, transaction).With("$round", roundId).With("$now", AdventureStore.Timestamp(now));
        await using var reader = await attempt.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new TurnJob(adventureId, reader.GetInt64(0), roundId, round, reader.GetInt32(1));
    }

    private static async Task<bool> FailBibleAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long? generation,
        string error, DateTimeOffset now, CancellationToken ct)
    {
        await using var update = connection.Command(
            """
            UPDATE campaign_bibles SET status = 'failed', error = $error, updated_at = $now
            WHERE adventure_id = $id AND status = 'pending' AND ($generation IS NULL OR generation = $generation)
            """, transaction).With("$id", adventureId).With("$generation", generation).With("$error", error).With("$now", AdventureStore.Timestamp(now));
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<bool> FailAttemptAsync(SqliteConnection connection, SqliteTransaction transaction, long dmTurnId, string error,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var update = connection.Command(
            "UPDATE dm_turns SET status = 'failed', error = $error, finished_at = $now WHERE id = $id AND status = 'pending'", transaction)
            .With("$id", dmTurnId).With("$error", error).With("$now", AdventureStore.Timestamp(now));
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<AdventureState?> StateAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", adventureId);
        return await command.ExecuteScalarAsync(ct) is string state ? AdventureText.ParseState(state) : null;
    }

    private static async Task SetStateAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, AdventureState state,
        CancellationToken ct)
    {
        await using var update = connection.Command("UPDATE adventures SET state = $state WHERE id = $id", transaction)
            .With("$id", adventureId).With("$state", state.ToDb());
        await update.ExecuteNonQueryAsync(ct);
    }

    private static Task<FeedEvent> AppendStateAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        AdventureStateEvent payload, string? liveKey, CancellationToken ct) =>
        FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.AdventureState,
            JsonSerializer.Serialize(payload, AppJsonContext.Default.AdventureStateEvent), payload.At, liveKey, ct);
}
