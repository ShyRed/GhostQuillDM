using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>Long stories without playing them: rounds and chapters written straight into the database of a <see cref="Table"/>, in the shape the server writes them.</summary>
public static class ToldStory
{
    private const string At = "\"at\":\"2026-12-01T00:00:00Z\"";

    /// <summary>Tells rounds <paramref name="from"/> to <paramref name="to"/>, an OOC message each, and adds <paramref name="chapters"/>, given by their rounds.</summary>
    public static void Write(Table table, int from, int to, (int First, int Last)[] chapters) => InTransaction(table, run =>
    {
        for (var round = from; round <= to; round++)
        {
            Event(run, "dm_turn_started", Started(round));
            Event(run, "dm_turn", $$"""{{{Of(round)}},"text":"The DM tells round {{round}}.","kind":"generated",{{At}}}""");
            Event(run, "ooc", $$"""{"author":"bob","authorId":{{table.BobMe.Id}},"text":"Message {{round}}",{{At}}}""");
        }
        Add(run, chapters);
    });

    /// <summary>The next round's DM turn has started, but there is none: it is being written, or, with <paramref name="failed"/>, it has failed.</summary>
    public static void Start(Table table, int round, bool failed = false) => InTransaction(table, run =>
    {
        Event(run, "dm_turn_started", Started(round));
        if (failed)
        {
            Event(run, "dm_turn_failed", $$"""{{{Of(round)}},"error":"timeout","regeneration":false,"autoRetry":true,{{At}}}""");
        }
    });

    /// <summary>The round's DM turn is written again: <paramref name="attempt"/> takes the place of the version before.</summary>
    public static void Rewrite(Table table, int round, int attempt) => InTransaction(table, run => Event(run, "dm_turn", Rewritten(round, attempt)));

    /// <summary>The payload of the event that says so.</summary>
    public static string Rewritten(int round, int attempt) =>
        $$"""{"roundId":{{1000 + round}},"round":{{round}},"attempt":{{attempt}},"text":"The DM tells round {{round}} again.","kind":"regenerated",{{At}}}""";

    private static string Of(int round) => $"\"roundId\":{1000 + round},\"round\":{round},\"attempt\":1";

    private static string Started(int round) =>
        $$"""{{{Of(round)}},"forced":false,"actions":[{"characterName":"Mira","holdingBack":false,"text":"Action {{round}}."}],{{At}}}""";

    private static void Event(Action<string, string?> run, string type, string data) =>
        run($"INSERT INTO feed_events (adventure_id, type, data, created_at) VALUES ($id, '{type}', $data, '2026-12-01T00:00:00Z')", data);

    /// <summary>The closed chapters are these from now on, as a rebuild leaves them, or the background work that closes one.</summary>
    public static void Close(Table table, params (int First, int Last)[] chapters) => InTransaction(table, run =>
    {
        run("DELETE FROM chapters WHERE adventure_id = $id", null);
        Add(run, chapters);
    });

    private static void Add(Action<string, string?> run, (int First, int Last)[] chapters)
    {
        // These rounds are in the feed only; the table wants a chapter to end with a played one.
        run("DROP TRIGGER IF EXISTS chapters_of_final_rounds", null);
        foreach (var (first, last) in chapters)
        {
            run($"""
                INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
                VALUES ($id, {first}, {last}, 'fallback', 'What happened from {first} to {last}.', {last - first + 1}, '2026-12-01T00:00:00Z')
                """, null);
        }
    }

    private static void InTransaction(Table table, Action<Action<string, string?>> write)
    {
        using var connection = new SqliteConnection($"Data Source={table.App.DatabasePath}");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        write((sql, data) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", table.Id);
            command.Parameters.AddWithValue("$data", data ?? "");
            command.ExecuteNonQuery();
        });
        transaction.Commit();
    }
}
