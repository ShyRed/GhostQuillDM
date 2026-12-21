using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Memory;

/// <summary>Why a chapter closed (<c>chapters.closed_by</c>).</summary>
public static class ChapterEnds
{
    /// <summary>The Archivist marked its last round as ending a scene.</summary>
    public const string Scene = "scene";

    /// <summary>It reached the server's chapter fallback, or the next chapter (a pinned one a rebuild kept) begins after it.</summary>
    public const string Fallback = "fallback";

    /// <summary>The host pressed "end chapter".</summary>
    public const string Host = "host";
}

/// <summary>A closed chapter: its number (its position), rounds, why it closed, its summary (empty when none of its rounds had one), and whether the host pinned it.</summary>
public sealed record ChapterView(int Number, int FirstRound, int LastRound, string ClosedBy, string Summary, int RoundsSummarized, bool Pinned,
    DateTimeOffset ClosedAt);

/// <summary>One synopsis of the adventure's history: the chapters it covers (through <see cref="ThroughRound"/>), its text, and whether it is pinned.</summary>
public sealed record SynopsisView(int ThroughRound, int Chapters, string Text, bool Pinned, DateTimeOffset CreatedAt);

/// <summary>
/// What the chapters job of a final round does (#21, ADR-0027): close the chapter from <see cref="Close"/>'s first round to this round, and/or
/// refresh the synopsis (<see cref="RefreshSynopsis"/>: false while the host's pinned synopsis is the current one).
/// </summary>
public sealed record ChapterDecision(int Round, ChapterClose? Close, bool RefreshSynopsis);

/// <summary>A chapter to close: its rounds and why.</summary>
public sealed record ChapterClose(int FirstRound, int LastRound, string ClosedBy);

/// <summary>
/// The open chapter as the host sees it: its number, first round, rounds played so far, the round the host ended it with, if they did, the chapter
/// fallback, and whether the host may end it now (<see cref="CanEnd"/>: it has a final round, so it would not end with a single round).
/// </summary>
public sealed record ChapterStatus(int Number, int FromRound, int Rounds, int? EndsWith, int FallbackRounds, bool CanEnd);

/// <summary>
/// Chapters and the synopsis in the database (migration 0020, #21, ADR-0027): which chapter a final round closes, what a close reads, storing a
/// close in its job's transaction, dropping what a rebuild invalidates, the host's "end chapter", and what the DM's prompt and admins see.
/// </summary>
public sealed class ChapterStore(Db db, ProviderStore providers, TokenCalibrationStore calibration, SettingsStore settings, IOptions<GhostQuillOptions> options)
{
    /// <summary>The context size a provider gets when it has none (the default of a new provider).</summary>
    private const int DefaultContextSize = 8192;

    /// <summary>
    /// The fewest rounds a chapter closes with at a scene's end (ADR-0027): the Archivist marks scenes often, and every close costs two utility calls
    /// and most of the DM prompt's cached prefix. The host's end and the fallback close shorter chapters too.
    /// </summary>
    public const int MinSceneRounds = 3;

    /// <summary>
    /// What the chapters job of final round <paramref name="round"/> does, read in the job's transaction (after the Archivist's job of the round is
    /// settled, so its <c>scene_ended</c> is known): null when nothing. A round inside a chapter that exists (a pinned one a rebuild kept) closes
    /// nothing, but refreshes the synopsis when that chapter ends with it and no synopsis covers it yet. Otherwise the open chapter (from the round
    /// after the newest chapter before, or 0) closes with this round when the host ended it here, when the Archivist marked the round as ending a
    /// scene and the chapter has at least <see cref="MinSceneRounds"/> rounds, when it has <paramref name="fallback"/> rounds (round 0 counts for
    /// chapter 1), or when the next chapter begins after it.
    /// </summary>
    public static async Task<ChapterDecision?> DecideAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round, int fallback,
        CancellationToken ct = default)
    {
        var chapters = await RoundsAsync(connection, transaction, adventureId, ct);
        var current = await CurrentSynopsisAsync(connection, transaction, adventureId, ct);
        var refresh = current is not { Pinned: true };
        if (chapters.FindIndex(c => c.First <= round && round <= c.Last) is var at and >= 0)
        {
            var covering = chapters[at];
            return covering.Last == round && refresh && covering.Summarized && (current is null || current.ThroughRound < round)
                ? new ChapterDecision(round, null, true)
                : null;
        }
        var start = chapters.Where(c => c.Last < round).Select(c => c.Last + 1).DefaultIfEmpty(0).Max();
        var next = chapters.Where(c => c.First > round).Select(c => c.First).DefaultIfEmpty(int.MaxValue).Min();
        string? closedBy;
        if (await ScalarAsync(connection, transaction, "SELECT EXISTS (SELECT 1 FROM chapter_ends WHERE adventure_id = $id AND round = $round)", adventureId,
            round, ct))
        {
            closedBy = ChapterEnds.Host;
        }
        else if (round - start + 1 >= MinSceneRounds && await ScalarAsync(connection, transaction,
            "SELECT EXISTS (SELECT 1 FROM round_archives WHERE adventure_id = $id AND round = $round AND scene_ended = 1)", adventureId, round, ct))
        {
            closedBy = ChapterEnds.Scene;
        }
        else
        {
            closedBy = round - start + 1 >= fallback || next == round + 1 ? ChapterEnds.Fallback : null;
        }
        return closedBy is null ? null : new ChapterDecision(round, new ChapterClose(start, round, closedBy), refresh);
    }

    private static async Task<bool> ScalarAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, long adventureId, int round,
        CancellationToken ct)
    {
        await using var find = connection.Command(sql, transaction).With("$id", adventureId).With("$round", round);
        return await find.ExecuteScalarAsync(ct) is long found && found != 0;
    }

    /// <summary>The adventure's chapters by their rounds, oldest first, and whether each has a summary.</summary>
    private static async Task<List<(int First, int Last, bool Summarized)>> RoundsAsync(SqliteConnection connection, SqliteTransaction? transaction,
        long adventureId, CancellationToken ct)
    {
        var chapters = new List<(int, int, bool)>();
        await using var find = connection.Command("SELECT first_round, last_round, summary <> '' FROM chapters WHERE adventure_id = $id ORDER BY first_round",
            transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            chapters.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetBoolean(2)));
        }
        return chapters;
    }

    /// <summary>The adventure's current synopsis: its newest one; null when it has none.</summary>
    internal static async Task<SynopsisView?> CurrentSynopsisAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        CancellationToken ct) =>
        (await SynopsesAsync(connection, transaction, adventureId, newestOnly: true, ct)).FirstOrDefault();

    private static async Task<List<SynopsisView>> SynopsesAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId, bool newestOnly,
        CancellationToken ct)
    {
        var synopses = new List<SynopsisView>();
        await using var find = connection.Command(newestOnly
            ? "SELECT through_round, chapters, text, pinned, created_at FROM synopses WHERE adventure_id = $id ORDER BY id DESC LIMIT 1"
            : "SELECT through_round, chapters, text, pinned, created_at FROM synopses WHERE adventure_id = $id ORDER BY id DESC", transaction)
            .With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            synopses.Add(new SynopsisView(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetBoolean(3),
                AdventureStore.ParseTime(reader.GetString(4))));
        }
        return synopses;
    }

    /// <summary>The adventure's closed chapters, oldest first, with their numbers.</summary>
    internal static async Task<List<ChapterView>> ChaptersAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId, CancellationToken ct)
    {
        var chapters = new List<ChapterView>();
        await using var find = connection.Command(
            """
            SELECT first_round, last_round, closed_by, summary, rounds_summarized, pinned, closed_at FROM chapters WHERE adventure_id = $id
            ORDER BY first_round
            """, transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            chapters.Add(new ChapterView(chapters.Count + 1, reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4),
                reader.GetBoolean(5), AdventureStore.ParseTime(reader.GetString(6))));
        }
        return chapters;
    }

    /// <summary>The adventure's current synopsis's text for the DM's prompt (empty without one), and its closed chapters.</summary>
    internal static async Task<(string Synopsis, List<ChapterView> Chapters)> ForPromptAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, CancellationToken ct) =>
        ((await CurrentSynopsisAsync(connection, transaction, adventureId, ct))?.Text ?? "", await ChaptersAsync(connection, transaction, adventureId, ct));

    /// <summary>Whether the adventure has a synopsis (no secret: the read limit counts on its cap then, ADR-0025).</summary>
    public async Task<bool> HasSynopsisAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT EXISTS (SELECT 1 FROM synopses WHERE adventure_id = $id)").With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) is long found && found != 0;
    }

    /// <summary>
    /// What the close of <paramref name="decision"/> reads: the chapter's round summaries (public), the summaries of every chapter before it, the
    /// synopsis now, the utility model's context and calibration, and the lengths asked for (by the narration model's prompt budget). Null when the
    /// adventure is gone.
    /// </summary>
    public async Task<ChapterInput?> ReadInputAsync(long adventureId, ChapterDecision decision, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        string language;
        long? providerId;
        await using (var find = connection.Command("SELECT language, provider_id FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            language = reader.GetString(0);
            providerId = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }
        var rounds = new List<RoundSummary>();
        if (decision.Close is { } close)
        {
            await using var find = connection.Command(
                """
                SELECT round, text FROM memories WHERE adventure_id = $id AND kind = 'round_summary' AND round BETWEEN $first AND $last ORDER BY round, id
                """, transaction).With("$id", adventureId).With("$first", close.FirstRound).With("$last", close.LastRound);
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rounds.Add(new RoundSummary(reader.GetInt32(0), reader.GetString(1)));
            }
        }
        var chapters = (await ChaptersAsync(connection, transaction, adventureId, ct)).Where(c => c.LastRound <= decision.Round).ToList();
        var number = chapters.Count(c => c.LastRound < decision.Round) + 1;
        var current = await CurrentSynopsisAsync(connection, transaction, adventureId, ct);
        var found = providerId is { } provider ? await providers.GetAsync(provider, ct) : null;
        var utilityPerToken = found is null
            ? TokenEstimates.Seed(language)
            : await calibration.CharsPerTokenAsync(found.Id, found.UtilityModelOrNarration, language, ct);
        var narration = found?.ContextSize ?? DefaultContextSize;
        var narrationPerToken = found is null ? TokenEstimates.Seed(language) : await calibration.CharsPerTokenAsync(found.Id, found.NarrationModel, language, ct);
        var (chapterLength, synopsisLength) = DmPrompts.MemoryLengths(language, narration, DmPrompts.ReplyReserve(narration, options.Value.DmMaxTokens),
            narrationPerToken);
        return new ChapterInput(adventureId, language, providerId, found?.UtilityContext ?? DefaultContextSize, utilityPerToken, number,
            decision.Close?.FirstRound ?? decision.Round, decision.Round, rounds,
            [.. chapters.Where(c => c.Summary.Length > 0).Select(c => new ChapterText(c.Number, c.FirstRound, c.LastRound, c.Summary))],
            current?.Text, current?.Pinned ?? false, chapterLength, synopsisLength);
    }

    /// <summary>
    /// Stores a close in the transaction that marks its job done (ADR-0017), so it happens once: the chapter with its summary (a scene's or the
    /// fallback's close also settles a host's end recorded for the round after it meanwhile, which meant this chapter)
    /// (<paramref name="summary"/>, empty when its rounds had none, built from <paramref name="summarized"/> round summaries), then the synopsis, if one
    /// was written (<paramref name="synopsis"/>, covering <paramref name="chapters"/> chapter summaries) and the current one is not pinned meanwhile.
    /// </summary>
    public static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, ChapterDecision decision, string summary,
        int summarized, string? synopsis, int chapters, DateTimeOffset now, CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        if (decision.Close is { } close)
        {
            await using var insert = connection.Command(
                """
                INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
                VALUES ($id, $first, $last, $by, $summary, $summarized, $at)
                """, transaction)
                .With("$id", adventureId).With("$first", close.FirstRound).With("$last", close.LastRound).With("$by", close.ClosedBy).With("$summary", summary)
                .With("$summarized", summarized).With("$at", at);
            await insert.ExecuteNonQueryAsync(ct);
            if (close.ClosedBy != ChapterEnds.Host)
            {
                // A host's end of the chapter asked for while this close was still to come (between its round becoming final and the close: the
                // Archivist's pass and this one) meant this chapter: it counts as done by this close, rather than ending the next one with a round.
                await using var satisfied = connection.Command("DELETE FROM chapter_ends WHERE adventure_id = $id AND round = $next", transaction)
                    .With("$id", adventureId).With("$next", close.LastRound + 1);
                await satisfied.ExecuteNonQueryAsync(ct);
            }
        }
        if (synopsis is null || await CurrentSynopsisAsync(connection, transaction, adventureId, ct) is { Pinned: true })
        {
            return;
        }
        await using (var insert = connection.Command(
            "INSERT INTO synopses (adventure_id, through_round, chapters, text, created_at) VALUES ($id, $through, $chapters, $text, $at)", transaction)
            .With("$id", adventureId).With("$through", decision.Round).With("$chapters", chapters).With("$text", synopsis).With("$at", at))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Part of a rebuild from round <paramref name="fromRound"/> (ADR-0021, ADR-0027), in its transaction: drops the chapter containing that round and
    /// every later one, and the synopses built from them, except what the host pinned, and replaces the chapters jobs from the first round of the
    /// chapter containing it (<paramref name="hook"/>) with new pending ones for every final round from there, which close the chapters again in
    /// round order, each after the Archivist's job of its round. If a chapters job of an earlier round was given up, they start from the chapter
    /// containing that round instead (the later ones would wait for it for ever). Returns the round they start from.
    /// </summary>
    public static async Task<int> DropDerivedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int fromRound, string hook,
        DateTimeOffset now, CancellationToken ct = default)
    {
        // A chapters job given up before that round holds back every later one: the chapters close again from it too.
        await using (var failed = connection.Command(
            "SELECT MIN(round) FROM turn_final_jobs WHERE adventure_id = $id AND hook = $hook AND state = 'failed' AND round < $from", transaction)
            .With("$id", adventureId).With("$hook", hook).With("$from", fromRound))
        {
            if (await failed.ExecuteScalarAsync(ct) is long given)
            {
                fromRound = (int)given;
            }
        }
        await using (var drop = connection.Command("DELETE FROM chapters WHERE adventure_id = $id AND last_round >= $from AND pinned = 0", transaction)
            .With("$id", adventureId).With("$from", fromRound))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        // The chapter containing the round now starts after the newest chapter before it (a pinned one containing the round stays, and its rounds' jobs do
        // nothing).
        var start = (await RoundsAsync(connection, transaction, adventureId, ct)).Where(c => c.Last < fromRound).Select(c => c.Last + 1).DefaultIfEmpty(0).Max();
        await using (var drop = connection.Command("DELETE FROM synopses WHERE adventure_id = $id AND through_round >= $start AND pinned = 0", transaction)
            .With("$id", adventureId).With("$start", start))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        await using (var drop = connection.Command("DELETE FROM turn_final_jobs WHERE adventure_id = $id AND hook = $hook AND round >= $start", transaction)
            .With("$id", adventureId).With("$hook", hook).With("$start", start))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        await using var enqueue = connection.Command(
            """
            INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at)
            SELECT adventure_id, id, number, $hook, $now FROM rounds
            WHERE adventure_id = $id AND number >= $start AND final_dm_turn_id IS NOT NULL ORDER BY number
            """, transaction)
            .With("$id", adventureId).With("$hook", hook).With("$start", start).With("$now", AdventureStore.Timestamp(now));
        await enqueue.ExecuteNonQueryAsync(ct);
        return start;
    }

    /// <summary>What the host's "end chapter" did.</summary>
    public enum EndResult { Done, NotFound, NotStarted, Finished, JustStarted }

    /// <summary>
    /// The host's "end chapter" (#21, ADR-0027), part of a command of the adventure: the open chapter closes with the next round to become final (the
    /// turn the host just read, while it is in its edit window; otherwise the round being played), once that round is archived. Stored as host input
    /// (<c>chapter_ends</c>), so a rebuild closes the chapter there again. Asking again before that round is final changes nothing. Refused
    /// (<see cref="EndResult.JustStarted"/>) while the open chapter has no final round yet: it would end with one round, typically right after a
    /// chapter closed by itself.
    /// </summary>
    public async Task<(EndResult Result, ChapterStatus? Status)> EndAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using (var connection = await db.OpenAsync(ct))
        await using (var transaction = connection.BeginTransaction(deferred: false))
        {
            await using (var find = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
            {
                switch (await find.ExecuteScalarAsync(ct) as string)
                {
                    case null:
                        return (EndResult.NotFound, null);
                    case "setup":
                        return (EndResult.NotStarted, null);
                    case "finished":
                        return (EndResult.Finished, null);
                }
            }
            if (!await HasFinalRoundAsync(connection, transaction, adventureId, ct))
            {
                return (EndResult.JustStarted, null);
            }
            await using (var insert = connection.Command(
                """
                INSERT OR IGNORE INTO chapter_ends (adventure_id, round, requested_at)
                SELECT $id, COALESCE(MAX(number) + 1, 0), $at FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL
                """, transaction).With("$id", adventureId).With("$at", AdventureStore.Timestamp(now)))
            {
                await insert.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        return (EndResult.Done, await StatusAsync(adventureId, ct));
    }

    /// <summary>Whether the open chapter has a final round: one after the newest closed chapter.</summary>
    private static async Task<bool> HasFinalRoundAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT EXISTS (SELECT 1 FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL
                           AND number > COALESCE((SELECT MAX(last_round) FROM chapters WHERE adventure_id = $id), -1))
            """, transaction).With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) is long found && found != 0;
    }

    /// <summary>The open chapter (<see cref="ChapterStatus"/>), for the host.</summary>
    public async Task<ChapterStatus> StatusAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var chapters = await RoundsAsync(connection, null, adventureId, ct);
        var from = chapters.Count == 0 ? 0 : chapters[^1].Last + 1;
        int final;
        await using (var find = connection.Command("SELECT COALESCE(MAX(number), -1) FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL")
            .With("$id", adventureId))
        {
            final = (int)(long)(await find.ExecuteScalarAsync(ct))!;
        }
        int? endsWith;
        await using (var find = connection.Command("SELECT MIN(round) FROM chapter_ends WHERE adventure_id = $id AND round >= $from AND round > $final")
            .With("$id", adventureId).With("$from", from).With("$final", final))
        {
            endsWith = await find.ExecuteScalarAsync(ct) is long round ? (int)round : null;
        }
        // The rounds of the open chapter so far: those played, the newest one included while its DM turn is in its edit window.
        int newest;
        await using (var find = connection.Command(
            """
            SELECT COALESCE(MAX(r.number), -1) FROM rounds r WHERE r.adventure_id = $id
            AND EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = r.id AND d.status = 'done')
            """).With("$id", adventureId))
        {
            newest = (int)(long)(await find.ExecuteScalarAsync(ct))!;
        }
        return new ChapterStatus(chapters.Count + 1, from, Math.Max(0, newest - from + 1), endsWith, await settings.GetChapterFallbackRoundsAsync(ct),
            await HasFinalRoundAsync(connection, null, adventureId, ct));
    }

    /// <summary>
    /// The host's edit of the summary of the chapter that begins with round <paramref name="firstRound"/> (#22, ADR-0030), in the caller's
    /// transaction (a command of the adventure): the summary is replaced and the chapter pinned, so a rebuild keeps it, with its rounds. Null when the
    /// adventure has no such chapter. A chapter is named by its first round, not its number: a rebuild drops unpinned chapters and keeps pinned
    /// ones, so numbers shift while the chapters close again, and an edit by number could land on another chapter.
    /// </summary>
    public static async Task<ChapterView?> SetSummaryAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int firstRound,
        string summary, CancellationToken ct = default)
    {
        if ((await ChaptersAsync(connection, transaction, adventureId, ct)).Find(c => c.FirstRound == firstRound) is not { } chapter)
        {
            return null;
        }
        await using var update = connection.Command("UPDATE chapters SET summary = $summary, pinned = 1 WHERE adventure_id = $id AND first_round = $first",
            transaction).With("$id", adventureId).With("$first", chapter.FirstRound).With("$summary", summary);
        await update.ExecuteNonQueryAsync(ct);
        return chapter with { Summary = summary, Pinned = true };
    }

    /// <summary>
    /// The host gives the chapter that begins with round <paramref name="firstRound"/> back to the Archivist (#22, ADR-0030), in the caller's
    /// transaction: it is no longer pinned, so the next rebuild that reaches it drops it and closes it again from its rounds; until then it stays as
    /// it is. Null when there is no such chapter; <see cref="ChapterView.Pinned"/> of the answer says whether it was pinned before.
    /// </summary>
    public static async Task<ChapterView?> UnpinChapterAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int firstRound,
        CancellationToken ct = default)
    {
        if ((await ChaptersAsync(connection, transaction, adventureId, ct)).Find(c => c.FirstRound == firstRound) is not { } chapter)
        {
            return null;
        }
        await using var update = connection.Command("UPDATE chapters SET pinned = 0 WHERE adventure_id = $id AND first_round = $first", transaction)
            .With("$id", adventureId).With("$first", chapter.FirstRound);
        await update.ExecuteNonQueryAsync(ct);
        return chapter;
    }

    /// <summary>
    /// The host's synopsis (#22, ADR-0030), in the caller's transaction: a new, pinned version covering what the current one covers, so it is the
    /// current one until the host unpins it (no refresh replaces it, a rebuild keeps it). Only the newest synopsis is ever pinned: the versions before
    /// it lose their pin, or a rebuild after an unpin would bring back an older host version as the current one, pinned. Null while the adventure has
    /// no synopsis yet (it gets its first when its first chapter closes).
    /// </summary>
    public static async Task<SynopsisView?> SetSynopsisAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, string text,
        DateTimeOffset now, CancellationToken ct = default)
    {
        if (await CurrentSynopsisAsync(connection, transaction, adventureId, ct) is not { } current)
        {
            return null;
        }
        await using (var unpin = connection.Command("UPDATE synopses SET pinned = 0 WHERE adventure_id = $id AND pinned = 1", transaction)
            .With("$id", adventureId))
        {
            await unpin.ExecuteNonQueryAsync(ct);
        }
        await using (var insert = connection.Command(
            "INSERT INTO synopses (adventure_id, through_round, chapters, text, pinned, created_at) VALUES ($id, $through, $chapters, $text, 1, $at)",
            transaction)
            .With("$id", adventureId).With("$through", current.ThroughRound).With("$chapters", current.Chapters).With("$text", text)
            .With("$at", AdventureStore.Timestamp(now)))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        return await CurrentSynopsisAsync(connection, transaction, adventureId, ct);
    }

    /// <summary>
    /// The host gives the synopsis back to the Archivist (#22, ADR-0030), in the caller's transaction: no synopsis of the adventure is pinned any more
    /// (older ones neither, so a rebuild brings back none), so the next chapter close refreshes it and a rebuild may drop it. Null while there is none;
    /// otherwise the current one and whether any synopsis was pinned before.
    /// </summary>
    public static async Task<(SynopsisView? Current, bool WasPinned)> UnpinSynopsisAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, CancellationToken ct = default)
    {
        int unpinned;
        await using (var update = connection.Command("UPDATE synopses SET pinned = 0 WHERE adventure_id = $id AND pinned = 1", transaction)
            .With("$id", adventureId))
        {
            unpinned = await update.ExecuteNonQueryAsync(ct);
        }
        return (await CurrentSynopsisAsync(connection, transaction, adventureId, ct), unpinned > 0);
    }

    /// <summary>
    /// Part of finishing the adventure (#22, ADR-0030), in its transaction (after its last DM turn became final): the open chapter closes with the
    /// newest final round, so the story's last chapter gets its summary and the synopsis covers it. It is recorded as the host's end of the chapter
    /// (<c>chapter_ends</c>, so a rebuild closes it there again), and that round's chapters job (<paramref name="hook"/>) decides again: one that
    /// already decided to close nothing is replaced by a new pending one, and a round without one (made final before #21) gets one. The close then
    /// runs in the background like any (ADR-0027), after the round's Archivist job. Nothing when the open chapter has no final round, when the
    /// round's chapters job is running (it is closing that chapter already) or was skipped by an admin (a skipped close never happens). Returns
    /// whether a job was queued.
    /// </summary>
    public static async Task<bool> FinishAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, string hook, DateTimeOffset now,
        CancellationToken ct = default)
    {
        if (!await HasFinalRoundAsync(connection, transaction, adventureId, ct))
        {
            return false;
        }
        long roundId;
        int last;
        await using (var find = connection.Command(
            "SELECT id, number FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL ORDER BY number DESC LIMIT 1", transaction)
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            (roundId, last) = (reader.GetInt64(0), reader.GetInt32(1));
        }
        await using (var find = connection.Command("SELECT state FROM turn_final_jobs WHERE round_id = $round AND hook = $hook", transaction)
            .With("$round", roundId).With("$hook", hook))
        {
            if (await find.ExecuteScalarAsync(ct) is "running" or "skipped")
            {
                return false;
            }
        }
        var at = AdventureStore.Timestamp(now);
        await using (var end = connection.Command("INSERT OR IGNORE INTO chapter_ends (adventure_id, round, requested_at) VALUES ($id, $round, $at)", transaction)
            .With("$id", adventureId).With("$round", last).With("$at", at))
        {
            await end.ExecuteNonQueryAsync(ct);
        }
        await using (var drop = connection.Command("DELETE FROM turn_final_jobs WHERE round_id = $round AND hook = $hook AND state = 'done'", transaction)
            .With("$round", roundId).With("$hook", hook))
        {
            await drop.ExecuteNonQueryAsync(ct);
        }
        await using var enqueue = connection.Command(
            """
            INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at) VALUES ($id, $round_id, $round, $hook, $at)
            ON CONFLICT (round_id, hook) DO NOTHING
            """, transaction)
            .With("$id", adventureId).With("$round_id", roundId).With("$round", last).With("$hook", hook).With("$at", at);
        await enqueue.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>The adventure's chapters, its synopses (newest first) and the chapters jobs, for the admins' memory view.</summary>
    public static async Task<(List<ChapterView> Chapters, List<SynopsisView> Synopses)> ViewAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, CancellationToken ct) =>
        (await ChaptersAsync(connection, transaction, adventureId, ct), await SynopsesAsync(connection, transaction, adventureId, newestOnly: false, ct));
}
