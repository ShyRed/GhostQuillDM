using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>
/// One attempt at a round's DM turn waiting to be written, how it came about (<see cref="AttemptKinds"/>: a first generation or a
/// regeneration; <see cref="AutoRetry"/> when it is the DM's automatic retry of the failed attempt before it, #11), and the live key its
/// streamed text goes under.
/// </summary>
public sealed record TurnJob(long AdventureId, long DmTurnId, long RoundId, int Round, int Attempt, string Kind = AttemptKinds.Generated,
    bool AutoRetry = false)
{
    /// <summary>A regeneration in the edit window: if it fails, the version before it stays the round's DM turn.</summary>
    public bool Regeneration => Kind == AttemptKinds.Regenerated;

    /// <summary>A fresh key per attempt (ADR-0013): streams skip live text of keys whose final event they already have.</summary>
    public string LiveKey => LiveKeyFor(RoundId, Attempt);

    public static string LiveKeyFor(long roundId, int attempt) => FormattableString.Invariant($"turn:{roundId}:{attempt}");
}

/// <summary>
/// What a start sets in motion: either the campaign bible's generation <see cref="BibleGeneration"/> (then the opening), or, when a
/// finished bible from an earlier start is kept, the <see cref="Opening"/> attempt straight away, written from <see cref="Bible"/>.
/// <see cref="Characters"/> are all the adventure's characters; the prompts show those with a player as player characters, and the NPCs (#14) apart.
/// </summary>
public sealed record StartPlan(long ProviderId, IReadOnlyList<Character> Characters, long BibleGeneration, TurnJob? Opening, string Bible);

/// <summary>
/// Reads and writes the campaign bible and the event log of rounds and DM turns (ADR-0001), together with the feed events that
/// announce the changes (ADR-0013): each write and its feed event commit in one transaction; the caller publishes the returned
/// event after the commit.
/// </summary>
public sealed class TurnStore(Db db, TurnFinalHooks hooks)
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
            opening = await NewAttemptAsync(connection, transaction, adventureId, 0, now, AttemptKinds.Generated, autoRetry: false, ct);
        }
        var appended = await AppendStateAsync(connection, transaction, adventureId, new AdventureStateEvent("active", now), null, ct);
        await transaction.CommitAsync(ct);
        // The opening shows the player characters and the NPCs a kick in Setup left (#14); OpeningInput.From picks them.
        return (StartResult.Started, new StartPlan(provider, characters, generation, opening, kept ?? string.Empty), appended);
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
            ? await NewAttemptAsync(connection, transaction, adventureId, 0, now, AttemptKinds.Generated, autoRetry: false, ct)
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
            // Changes to the cast during the failed start were dated to round 1; back in Setup the next opening shows them (#14).
            await CastRounds.BackToSetupAsync(connection, transaction, adventureId, ct);
            appended = await AppendStateAsync(connection, transaction, adventureId,
                new AdventureStateEvent("setup", now, new StartFailure(stage, error)), opening?.LiveKey, ct);
        }
        await transaction.CommitAsync(ct);
        return appended;
    }

    /// <summary>
    /// Stores a finished DM turn: its narration verbatim and its mechanical tags apart (<paramref name="mechanics"/>, ADR-0019), with what the DM read of each action of the round (<paramref name="reads"/>), and appends its
    /// feed event, which ends the attempt's live text, and opens the next round's player phase (ADR-0015) unless a regeneration finds it
    /// open already. If the adventure finished meanwhile, the turn is not shown: the attempt is recorded as failed
    /// (<c>adventure_finished</c>) and null returned. <paramref name="verbatimFrom"/> and <paramref name="summariesFrom"/>: where the prompt's verbatim
    /// window and compacted summaries started (#19, ADR-0025), from which the next turn starts its own.
    /// </summary>
    public async Task<FeedEvent?> RecordTurnAsync(TurnJob job, string text, TokenUsage? usage, string? finishReason, DateTimeOffset now,
        IReadOnlyList<ActionRead>? reads = null, ExtractedTags? mechanics = null, CancellationToken ct = default, int? verbatimFrom = null, int? summariesFrom = null)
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
        // Before the attempt settles: what the DM read is written with it, and not at all for an attempt no longer pending.
        await using (var read = connection.Command(
            """
            INSERT INTO dm_turn_reads (dm_turn_id, action_id, reading)
            SELECT $turn, $action, $reading WHERE EXISTS (SELECT 1 FROM dm_turns WHERE id = $turn AND status = 'pending')
            """, transaction).With("$turn", job.DmTurnId).With("$action", 0L).With("$reading", ""))
        {
            foreach (var (actionId, reading) in reads ?? [])
            {
                read.Parameters["$action"].Value = actionId;
                read.Parameters["$reading"].Value = reading;
                await read.ExecuteNonQueryAsync(ct);
            }
        }
        var tags = await ResolveAsync(connection, transaction, job.AdventureId, mechanics?.Tags ?? [], ct);
        await using (var update = connection.Command(
            """
            UPDATE dm_turns SET status = 'done', text = $text, prompt_tokens = $prompt, completion_tokens = $completion,
                finish_reason = $finish, finished_at = $now, mechanics = $mechanics, mechanics_error = $mechanicsError, verbatim_from = $verbatimFrom,
                summaries_from = $summariesFrom
            WHERE id = $id AND status = 'pending'
            """, transaction)
            .With("$id", job.DmTurnId)
            .With("$verbatimFrom", verbatimFrom)
            .With("$summariesFrom", summariesFrom)
            .With("$text", text)
            .With("$mechanics", MechanicsJson(tags))
            .With("$mechanicsError", mechanics?.Error)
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
        // After a regeneration the next round's phase is open already; its deadline clock stood still meanwhile and runs again (#12).
        await TurnDeadlineStore.RegenerationSettledAsync(connection, transaction, job.DmTurnId, now, ct);
        // The next round's row is its player phase opening (after a regeneration it is open already, and stays as it is).
        await using (var next = connection.Command(
            "INSERT INTO rounds (adventure_id, number, created_at) VALUES ($id, $next, $now) ON CONFLICT (adventure_id, number) DO NOTHING",
            transaction).With("$id", job.AdventureId).With("$next", job.Round + 1).With("$now", AdventureStore.Timestamp(now)))
        {
            await next.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new DmTurnEvent(job.RoundId, job.Round, job.Attempt, text, now, job.Kind, job.AutoRetry),
            AppJsonContext.Default.DmTurnEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, job.AdventureId, TurnEventTypes.DmTurn, data, now, job.LiveKey, ct);
        await transaction.CommitAsync(ct);
        return appended;
    }

    /// <summary>
    /// Records that an attempt at a round's DM turn (round 1 on, or a regeneration of any round) failed with <paramref name="error"/> and
    /// appends a <see cref="TurnEventTypes.DmTurnFailed"/> event, which ends its live text everywhere. The round's actions stay final; the
    /// host can start its DM turn again (ADR-0015). A failed regeneration leaves the version before it as the round's DM turn, its edit
    /// window open (ADR-0017). Null when the attempt was already settled (e.g. dropped by a finish).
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
        var data = JsonSerializer.Serialize(new DmTurnFailedEvent(job.RoundId, job.Round, job.Attempt, error, now, job.Regeneration, job.AutoRetry),
            AppJsonContext.Default.DmTurnFailedEvent);
        return await FeedStore.AppendAsync(connection, transaction, job.AdventureId, TurnEventTypes.DmTurnFailed, data, now, job.LiveKey, ct);
    }

    /// <summary>
    /// The DM's automatic retry (#11): records that attempt <paramref name="job"/> failed with <paramref name="error"/>, a transient error,
    /// and adds the next attempt at the round's DM turn, of the same kind and marked as the automatic retry, with a
    /// <see cref="TurnEventTypes.DmTurnRetrying"/> event that ends the failed attempt's live text everywhere. Null when there is nothing to
    /// retry: the attempt was settled meanwhile (a finish dropped it) or the adventure is gone.
    /// </summary>
    public async Task<(TurnJob? Next, FeedEvent? Event)> RetryTurnAsync(TurnJob job, string error, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (await StateAsync(connection, transaction, job.AdventureId, ct) is not (AdventureState.Active or AdventureState.Paused)
            || !await FailAttemptAsync(connection, transaction, job.DmTurnId, error, now, ct))
        {
            return (null, null);
        }
        var next = await NewAttemptAsync(connection, transaction, job.AdventureId, job.Round, now, job.Kind, autoRetry: true, ct);
        var data = JsonSerializer.Serialize(new DmTurnRetryingEvent(job.RoundId, job.Round, next.Attempt, job.Attempt, error, now, job.Regeneration),
            AppJsonContext.Default.DmTurnRetryingEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, job.AdventureId, TurnEventTypes.DmTurnRetrying, data, now, job.LiveKey, ct);
        await transaction.CommitAsync(ct);
        return (next, appended);
    }

    public enum ChangeResult { Changed, NotFound, WrongState, Finished }

    /// <summary>
    /// Moves the adventure from one of <paramref name="from"/> to <paramref name="to"/> and announces it on the feed. Finishing makes the
    /// latest DM turn final if it is still in its edit window (<see cref="TurnFinal"/>, ADR-0017), after dropping a regeneration of it, and closes
    /// the open chapter with the newest final round (<see cref="ChapterStore.FinishAsync"/>); the caller then runs the turn final jobs.
    /// </summary>
    public async Task<(ChangeResult Result, List<FeedEvent> Events, TurnFinal? Final)> ChangeStateAsync(long adventureId, AdventureState[] from,
        AdventureState to, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var state = await StateAsync(connection, transaction, adventureId, ct);
        if (state is not { } current)
        {
            return (ChangeResult.NotFound, [], null);
        }
        if (!from.Contains(current))
        {
            return (current == AdventureState.Finished ? ChangeResult.Finished : ChangeResult.WrongState, [], null);
        }
        await SetStateAsync(connection, transaction, adventureId, to, ct);
        // A pause stops the turn deadline's clock; resuming gives the phase back the time it had left (#12).
        await TurnDeadlineStore.ChangeClockAsync(connection, transaction, adventureId, current, to, now, ct);
        string? liveKey = null;
        var events = new List<FeedEvent>();
        TurnFinal? final = null;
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
                SELECT r.id, d.attempt, d.id, r.number, d.kind, d.auto_retry FROM dm_turns d JOIN rounds r ON r.id = d.round_id
                WHERE r.adventure_id = $id AND d.status = 'pending' ORDER BY d.id DESC LIMIT 1
                """, transaction).With("$id", adventureId);
            TurnJob? dropped = null;
            await using (var reader = await writing.ExecuteReaderAsync(ct))
            {
                if (await reader.ReadAsync(ct))
                {
                    liveKey = TurnJob.LiveKeyFor(reader.GetInt64(0), reader.GetInt32(1));
                    dropped = new TurnJob(adventureId, reader.GetInt64(2), reader.GetInt64(0), reader.GetInt32(3), reader.GetInt32(1), reader.GetString(4),
                        reader.GetBoolean(5));
                }
            }
            // A dropped regeneration says so explicitly, so every browser, replaying or live, settles back on the version before it; so does a
            // dropped automatic retry (#11), so no browser keeps the note that the DM is starting over.
            if (dropped is { Regeneration: true } or { AutoRetry: true }
                && await FailTurnAsync(connection, transaction, dropped, AdventureErrors.AdventureFinished, now, ct) is { } failed)
            {
                events.Add(failed);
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
            // The story is over: its last turn is final, so it is remembered (ADR-0017).
            (final, var closed) = await CloseEditWindowAsync(connection, transaction, adventureId, hooks.Names, now, ct);
            if (closed is not null)
            {
                events.Add(closed);
            }
            // And its open chapter closes with it, so the Codex has the story's last chapter (#22, ADR-0030).
            if (hooks.Names.Contains(ChapterHook.HookName))
            {
                await ChapterStore.FinishAsync(connection, transaction, adventureId, ChapterHook.HookName, now, ct);
            }
        }
        events.Add(await AppendStateAsync(connection, transaction, adventureId, new AdventureStateEvent(to.ToDb(), now), liveKey, ct));
        await transaction.CommitAsync(ct);
        return (ChangeResult.Changed, events, final);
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
            SELECT r.adventure_id, d.id, r.id, r.number, d.attempt, d.kind, d.auto_retry FROM dm_turns d JOIN rounds r ON r.id = d.round_id
            WHERE d.status = 'pending' ORDER BY d.id
            """))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                turns.Add(new TurnJob(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4),
                    reader.GetString(5), reader.GetBoolean(6)));
            }
        }
        await connection.CloseAsync();
        foreach (var adventureId in bibles)
        {
            await FailStartAsync(adventureId, TurnErrors.Interrupted, null, null, now, ct);
        }
        foreach (var turn in turns)
        {
            if (turn.Round == 0 && !turn.Regeneration)
            {
                await FailStartAsync(turn.AdventureId, TurnErrors.Interrupted, turn, null, now, ct);
                continue;
            }
            // A later round's turn fails like any other: everyone sees it, and the host can start it again (ADR-0015). A regeneration
            // fails as one: the version before it stays the round's DM turn, its edit window still open (ADR-0017).
            await FailTurnAsync(turn, TurnErrors.Interrupted, now, ct);
        }
        return bibles.Count + turns.Count;
    }

    /// <summary>
    /// The host regenerates the latest DM turn, of round <paramref name="round"/>, during its edit window (ADR-0017): a new pending attempt
    /// at it (<see cref="AttemptKinds.Regenerated"/>), announced by a <see cref="TurnEventTypes.DmTurnRegenerating"/> event. The version
    /// shown stays the round's DM turn until the new one is stored. Refused unless the adventure is Active, for a turn that is final or is
    /// being regenerated, and for a round whose DM turn is not the latest written one.
    /// </summary>
    public async Task<(RoundStore.PlayResult Result, TurnJob? Job, FeedEvent? Event)> RegenerateAsync(long adventureId, int round, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var (refusal, _) = await InEditWindowAsync(connection, transaction, adventureId, round, allowPaused: false, ct);
        if (refusal != RoundStore.PlayResult.Done)
        {
            return (refusal, null, null);
        }
        var job = await NewAttemptAsync(connection, transaction, adventureId, round, now, AttemptKinds.Regenerated, autoRetry: false, ct);
        var data = JsonSerializer.Serialize(new DmTurnRegeneratingEvent(job.RoundId, job.Round, job.Attempt, now), AppJsonContext.Default.DmTurnRegeneratingEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.DmTurnRegenerating, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (RoundStore.PlayResult.Done, job, appended);
    }

    /// <summary>
    /// The host replaces the text of the latest DM turn, of round <paramref name="round"/>, during its edit window (ADR-0017): a new attempt
    /// (<see cref="AttemptKinds.Edited"/>), done at once with <paramref name="text"/> (the narration) verbatim and <paramref name="tags"/> as its
    /// mechanics (ADR-0019), which becomes the round's DM turn; its
    /// <see cref="TurnEventTypes.DmTurn"/> event shows it to everyone. Refused like <see cref="RegenerateAsync"/>, but allowed while Paused
    /// (no DM call starts), and refused as <see cref="RoundStore.PlayResult.Changed"/> unless <paramref name="basedOn"/> is the attempt that
    /// is the round's DM turn now, so an edit made from an older version never silently replaces a newer one.
    /// </summary>
    public async Task<(RoundStore.PlayResult Result, FeedEvent? Event)> EditAsync(long adventureId, int round, int basedOn, string text,
        IReadOnlyList<MechanicalTag> tags, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var (refusal, latest) = await InEditWindowAsync(connection, transaction, adventureId, round, allowPaused: true, ct);
        if (refusal != RoundStore.PlayResult.Done || latest is null)
        {
            return (refusal, null);
        }
        if (latest.Attempt != basedOn)
        {
            return (RoundStore.PlayResult.Changed, null);
        }
        var resolved = await ResolveAsync(connection, transaction, adventureId, tags, ct);
        int attempt;
        await using (var insert = connection.Command(
            """
            INSERT INTO dm_turns (round_id, attempt, status, kind, text, created_at, finished_at, mechanics)
            SELECT $round, MAX(attempt) + 1, 'done', 'edited', $text, $now, $now, $mechanics FROM dm_turns WHERE round_id = $round
            RETURNING attempt
            """, transaction).With("$round", latest.RoundId).With("$text", text).With("$now", AdventureStore.Timestamp(now))
            .With("$mechanics", MechanicsJson(resolved)))
        {
            attempt = (int)(long)(await insert.ExecuteScalarAsync(ct))!;
        }
        var data = JsonSerializer.Serialize(new DmTurnEvent(latest.RoundId, round, attempt, text, now, AttemptKinds.Edited), AppJsonContext.Default.DmTurnEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.DmTurn, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (RoundStore.PlayResult.Done, appended);
    }

    /// <summary>The adventure's latest written DM turn: the round, its newest done attempt, and whether it is final or being regenerated.</summary>
    internal sealed record LatestTurn(long RoundId, int Round, long DmTurnId, int Attempt, string Kind, string Text, bool Final, bool Regenerating,
        string Mechanics = "[]", string? MechanicsError = null);

    /// <summary>The adventure's latest written DM turn (the newest round with a done attempt), or null before the opening is written.</summary>
    internal static async Task<LatestTurn?> LatestTurnAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT r.id, r.number, d.id, d.attempt, d.kind, d.text, r.final_dm_turn_id IS NOT NULL,
                   EXISTS (SELECT 1 FROM dm_turns p WHERE p.round_id = r.id AND p.status = 'pending'), d.mechanics, d.mechanics_error
            FROM rounds r JOIN dm_turns d ON d.round_id = r.id AND d.status = 'done'
            WHERE r.adventure_id = $id
            ORDER BY r.number DESC, d.attempt DESC LIMIT 1
            """, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new LatestTurn(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5),
                reader.GetBoolean(6), reader.GetBoolean(7), reader.GetString(8), reader.GetNullableString(9))
            : null;
    }

    /// <summary>
    /// Whether the host may regenerate or edit round <paramref name="round"/>'s DM turn now: the adventure is Active (or Paused, if
    /// <paramref name="allowPaused"/>), the round's turn is the latest written one, not final and not being regenerated.
    /// </summary>
    private static async Task<(RoundStore.PlayResult Result, LatestTurn? Latest)> InEditWindowAsync(SqliteConnection connection,
        SqliteTransaction transaction, long adventureId, int round, bool allowPaused, CancellationToken ct)
    {
        var refusal = await StateAsync(connection, transaction, adventureId, ct) switch
        {
            null => RoundStore.PlayResult.NotFound,
            AdventureState.Finished => RoundStore.PlayResult.Finished,
            AdventureState.Active => RoundStore.PlayResult.Done,
            AdventureState.Paused when allowPaused => RoundStore.PlayResult.Done,
            _ => RoundStore.PlayResult.NotActive,
        };
        if (refusal != RoundStore.PlayResult.Done)
        {
            return (refusal, null);
        }
        var latest = await LatestTurnAsync(connection, transaction, adventureId, ct);
        if (latest is null || round > latest.Round)
        {
            return (RoundStore.PlayResult.InvalidRound, null);
        }
        if (round < latest.Round || latest.Final)
        {
            return (RoundStore.PlayResult.Final, null);
        }
        return latest.Regenerating ? (RoundStore.PlayResult.Regenerating, null) : (RoundStore.PlayResult.Done, latest);
    }

    /// <summary>
    /// Closes the edit window of the adventure's latest written DM turn, if it is still open: its newest done attempt becomes final, one
    /// "turn final" job per hook in <paramref name="hooks"/> is added (the outbox, ADR-0017), and a <see cref="TurnEventTypes.DmTurnFinal"/>
    /// event says so. Part of the transaction of the next round's first action, of the next round's DM turn starting with everyone
    /// holding back, or of the finish; after the commit the caller lets <see cref="TurnFinality.RunDueAsync"/> run the jobs. Nothing when
    /// there is no such turn or it is final already.
    /// </summary>
    internal static async Task<(TurnFinal? Final, FeedEvent? Event)> CloseEditWindowAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, IEnumerable<string> hooks, DateTimeOffset now, CancellationToken ct)
    {
        if (await LatestTurnAsync(connection, transaction, adventureId, ct) is not { Final: false } latest)
        {
            return (null, null);
        }
        await using (var update = connection.Command("UPDATE rounds SET final_dm_turn_id = $turn, final_at = $now WHERE id = $id", transaction)
            .With("$id", latest.RoundId).With("$turn", latest.DmTurnId).With("$now", AdventureStore.Timestamp(now)))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        await using (var job = connection.Command(
            """
            INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at) VALUES ($id, $round, $number, $hook, $now)
            ON CONFLICT (round_id, hook) DO NOTHING
            """, transaction)
            .With("$id", adventureId).With("$round", latest.RoundId).With("$number", latest.Round).With("$hook", "")
            .With("$now", AdventureStore.Timestamp(now)))
        {
            foreach (var hook in hooks)
            {
                job.Parameters["$hook"].Value = hook;
                await job.ExecuteNonQueryAsync(ct);
            }
        }
        var data = JsonSerializer.Serialize(new DmTurnFinalEvent(latest.RoundId, latest.Round, latest.Attempt, now), AppJsonContext.Default.DmTurnFinalEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.DmTurnFinal, data, now, null, ct);
        return (new TurnFinal(adventureId, latest.RoundId, latest.Round, latest.DmTurnId, latest.Attempt, latest.Kind, latest.Text, now), appended);
    }

    /// <summary>
    /// Opens round <paramref name="round"/> if needed and adds a pending attempt of <paramref name="kind"/> at its DM turn (the DM's automatic
    /// retry of the failed attempt before it if <paramref name="autoRetry"/>).
    /// </summary>
    internal static async Task<TurnJob> NewAttemptAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        DateTimeOffset now, string kind, bool autoRetry, CancellationToken ct)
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
            INSERT INTO dm_turns (round_id, attempt, status, kind, auto_retry, created_at)
            SELECT $round, COALESCE(MAX(attempt), 0) + 1, 'pending', $kind, $retry, $now FROM dm_turns WHERE round_id = $round
            RETURNING id, attempt
            """, transaction).With("$round", roundId).With("$kind", kind).With("$retry", autoRetry ? 1 : 0).With("$now", AdventureStore.Timestamp(now));
        await using var reader = await attempt.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new TurnJob(adventureId, reader.GetInt64(0), roundId, round, reader.GetInt32(1), kind, autoRetry);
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
        await using (var update = connection.Command(
            "UPDATE dm_turns SET status = 'failed', error = $error, finished_at = $now WHERE id = $id AND status = 'pending'", transaction)
            .With("$id", dmTurnId).With("$error", error).With("$now", AdventureStore.Timestamp(now)))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                return false;
            }
        }
        // A regeneration stopped the next round's deadline clock while it ran (#12); it runs again from now.
        await TurnDeadlineStore.RegenerationSettledAsync(connection, transaction, dmTurnId, now, ct);
        return true;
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

    /// <summary>
    /// The tags with the character each names resolved (#13): the character with a player of that name now, ignoring case, or none. Stored
    /// with the attempt, so the hook and the next round's check requests find the character by id however it is renamed later.
    /// </summary>
    private static async Task<List<MechanicalTag>> ResolveAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        IReadOnlyList<MechanicalTag> tags, CancellationToken ct)
    {
        if (tags.Count == 0)
        {
            return [];
        }
        var characters = await MechanicsCharacter.ListAsync(connection, transaction, adventureId, ct);
        return [.. tags.Select(t => t with { CharacterId = MechanicsCharacter.Named(characters, t.Character)?.Id })];
    }

    /// <summary>Mechanical tags as stored in <c>dm_turns.mechanics</c>.</summary>
    internal static string MechanicsJson(IReadOnlyList<MechanicalTag> tags) =>
        JsonSerializer.Serialize([.. tags], AppJsonContext.Default.ListMechanicalTag);

    /// <summary>The mechanical tags stored in <c>dm_turns.mechanics</c>.</summary>
    internal static List<MechanicalTag> ReadMechanics(string json) =>
        JsonSerializer.Deserialize(json, AppJsonContext.Default.ListMechanicalTag) ?? [];

    private static Task<FeedEvent> AppendStateAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        AdventureStateEvent payload, string? liveKey, CancellationToken ct) =>
        FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.AdventureState,
            JsonSerializer.Serialize(payload, AppJsonContext.Default.AdventureStateEvent), payload.At, liveKey, ct);
}
