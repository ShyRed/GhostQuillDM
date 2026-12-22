using GhostQuillDM.Data;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

/// <summary>
/// Migration 0006 on a database from before #9 (schema version 5): adventures under way, whose opening is stored, get round 1's
/// player phase; adventures in Setup, finished ones and starts still waiting for their opening do not (ADR-0015).
/// </summary>
public sealed class MigrationTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    /// <summary>A database at schema version 5 with one adventure per (state, whether its opening is stored).</summary>
    private void CreateVersion5Database()
    {
        Directory.CreateDirectory(_directory);
        using var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}");
        connection.Open();
        foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number <= 5))
        {
            using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            Execute(connection, reader.ReadToEnd());
            Execute(connection, $"PRAGMA user_version = {number};");
        }
        Execute(connection, """
            INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
            VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
            """);
        var adventures = new (int Id, string State, string? Opening)[]
        {
            (1, "active", "done"), (2, "paused", "done"), (3, "finished", "done"), (4, "setup", "failed"), (5, "active", "pending"), (6, "setup", null),
        };
        foreach (var (id, state, opening) in adventures)
        {
            Execute(connection, $"""
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES ({id}, 1, 'Adventure {id}', 'en', 4, 'CODE000{id}', '2026-12-01T00:00:00Z', '{state}');
                """);
            if (opening is not null)
            {
                Execute(connection, $"""
                    INSERT INTO rounds (adventure_id, number, created_at) VALUES ({id}, 0, '2026-12-01T00:00:00Z');
                    INSERT INTO dm_turns (round_id, attempt, status, text, created_at)
                    VALUES ((SELECT id FROM rounds WHERE adventure_id = {id}), 1, '{opening}', '{(opening == "done" ? "The opening." : "")}', '2026-12-01T00:00:00Z');
                    """);
            }
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Adventures_under_way_with_a_stored_opening_get_round_one_and_no_others_do()
    {
        CreateVersion5Database();

        using var app = new TestApp(dataDirectory: _directory);
        // Starting the server migrates the database (and records the pending opening as interrupted).
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        Assert.Equal(1, app.Scalar("SELECT COUNT(*) FROM rounds WHERE adventure_id = 1 AND number = 1"));
        Assert.Equal(1, app.Scalar("SELECT COUNT(*) FROM rounds WHERE adventure_id = 2 AND number = 1"));
        Assert.Equal(2, app.Scalar("SELECT COUNT(*) FROM rounds WHERE number = 1"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM actions"));
        // The opening still under way was interrupted by the upgrade's restart: back to Setup, nothing opened.
        Assert.Equal("setup", app.Text("SELECT state FROM adventures WHERE id = 5"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM rounds WHERE adventure_id IN (3, 4, 5, 6) AND number > 0"));
    }

    [Fact]
    public async Task Migration_7_gives_existing_actions_no_condensed_version_and_keeps_the_actions_of_started_rounds_final()
    {
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number <= 6))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'Adventure', 'en', 4, 'CODE0001', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (1, 1, 1, '2026-12-01T00:00:00Z'), (2, 1, 2, '2026-12-01T00:00:00Z');
                INSERT INTO actions (round_id, character_name, kind, text, created_at, updated_at)
                VALUES (1, 'Mira', 'action', 'Started.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                       (2, 'Mira', 'action', 'Open.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (round_id, attempt, status, text, created_at) VALUES (1, 1, 'done', 'Done.', '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(2, app.Scalar("SELECT COUNT(*) FROM actions WHERE condensed_state = 'none' AND condensed_text IS NULL AND version = 1"));
        Assert.Contains("final", Assert.Throws<SqliteException>(() =>
            app.Scalar("UPDATE actions SET condensed_state = 'author', condensed_text = 'x' WHERE round_id = 1 RETURNING 0")).Message);
        Assert.Equal(0, app.Scalar("UPDATE actions SET condensed_state = 'author', condensed_text = 'x' WHERE round_id = 2 RETURNING 0"));
        // A condensed text exists exactly for done and author-written versions.
        Assert.Throws<SqliteException>(() => app.Scalar("UPDATE actions SET condensed_state = 'done', condensed_text = NULL WHERE round_id = 2 RETURNING 0"));
        Assert.Throws<SqliteException>(() => app.Scalar("UPDATE actions SET condensed_state = 'failed', condensed_text = NULL WHERE round_id = 2 RETURNING 0"));
    }

    [Fact]
    public async Task Migration_8_makes_played_rounds_final_leaves_the_latest_turn_in_its_edit_window_and_adds_no_jobs_for_history()
    {
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number <= 7))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                """);
            // Each adventure: its state, then per round (number, actions, attempts as status[:status...]).
            var adventures = new (int Id, string State, (int Number, bool Acted, string Attempts)[] Rounds)[]
            {
                (1, "active", [(0, false, "done"), (1, true, "failed:done"), (2, false, "")]),  // under way, round 1 in its window
                (2, "finished", [(0, false, "done"), (1, false, "")]),                         // finished in round 1's player phase
                (3, "active", [(0, false, "done"), (1, true, "")]),                            // an action in round 1
                (4, "setup", []),                                                              // never started
                (5, "setup", [(0, false, "failed")]),                                          // the opening failed
                (6, "paused", [(0, false, "done"), (1, false, "")]),                           // paused in the window
                (7, "paused", [(0, false, "done"), (1, true, "")]),                            // paused after an action
                (8, "active", [(0, false, "done"), (1, true, "pending")]),                     // round 1's turn being written
                (9, "active", [(0, false, "done"), (1, true, "failed")]),                      // round 1's turn failed
                (10, "finished", [(0, false, "done"), (1, true, "failed")]),                   // finished while round 1 was written
            };
            foreach (var (id, state, rounds) in adventures)
            {
                Execute(connection, $"""
                    INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                    VALUES ({id}, 1, 'Adventure {id}', 'en', 4, 'CODE{id:D4}', '2026-12-01T00:00:00Z', '{state}');
                    """);
                foreach (var (number, acted, attempts) in rounds)
                {
                    var roundId = id * 10 + number;
                    Execute(connection, $"INSERT INTO rounds (id, adventure_id, number, created_at) VALUES ({roundId}, {id}, {number}, '2026-12-01T00:00:00Z');");
                    if (acted)
                    {
                        Execute(connection, $"""
                            INSERT INTO actions (round_id, character_name, kind, text, created_at, updated_at)
                            VALUES ({roundId}, 'Mira', 'action', 'Acted.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                            """);
                    }
                    var attempt = 0;
                    foreach (var status in attempts.Split(':', StringSplitOptions.RemoveEmptyEntries))
                    {
                        attempt++;
                        Execute(connection, $"""
                            INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at)
                            VALUES ({roundId * 10 + attempt}, {roundId}, {attempt}, '{status}', '{(status == "done" ? "Told." : "")}', '2026-12-01T00:00:00Z');
                            """);
                    }
                }
            }
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        // Final: a round whose next round has an action or a DM turn, and a finished adventure's last written round.
        long[] final = [10, 20, 30, 70, 80, 90, 100];
        Assert.Equal(final, Rounds(app, "final_dm_turn_id IS NOT NULL AND final_at IS NOT NULL"));
        // Still in its window: the latest written turn of an adventure under way or paused.
        Assert.Equal([11, 60], Rounds(app, "final_dm_turn_id IS NULL AND EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = rounds.id AND d.status = 'done')"));
        Assert.Equal(0, app.Count("turn_final_jobs"));
        Assert.Equal(0, app.Count("dm_turn_reads"));
        Assert.Equal("generated", app.Text("SELECT DISTINCT kind FROM dm_turns"));
        // Round 1's turn being written was interrupted by the upgrade's restart; its round stays open for the host to start again.
        Assert.Equal("interrupted", app.Text("SELECT error FROM dm_turns WHERE round_id = 81"));
        // A new action in adventure 1's round 2, or adventure 6's round 1, still needs the turn before it to become final first.
        Assert.Contains("edit window", Assert.Throws<SqliteException>(() => app.Scalar(
            "INSERT INTO actions (round_id, character_name, kind, text, created_at, updated_at) VALUES (12, 'Mira', 'action', 'x', '', '') RETURNING 0")).Message);
        Assert.Contains("edit window", Assert.Throws<SqliteException>(() => app.Scalar(
            "INSERT INTO dm_turns (round_id, attempt, status, created_at) VALUES (61, 1, 'pending', '') RETURNING 0")).Message);
        // final_at never stands alone.
        Assert.Throws<SqliteException>(() => app.Scalar("UPDATE rounds SET final_at = 'x' WHERE id = 60 RETURNING 0"));
    }

    [Fact]
    public async Task Migration_9_marks_no_existing_attempt_as_an_automatic_retry_and_allows_one_only_after_a_failed_attempt()
    {
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number <= 8))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            // An adventure under way: the opening final, round 1 failed once, round 2 never reached.
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'Adventure', 'en', 4, 'CODE0001', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (10, 1, 0, '2026-12-01T00:00:00Z'), (11, 1, 1, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (100, 10, 1, 'done', 'Told.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 100, final_at = '2026-12-01T00:00:00Z' WHERE id = 10;
                INSERT INTO actions (round_id, character_name, kind, text, created_at, updated_at)
                VALUES (11, 'Mira', 'action', 'Acted.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, error, created_at) VALUES (110, 11, 1, 'failed', 'provider_error', '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE auto_retry <> 0"));
        static string Insert(int attempt, string status, string kind = "generated") =>
            $"INSERT INTO dm_turns (round_id, attempt, status, kind, auto_retry, created_at) VALUES (11, {attempt}, '{status}', '{kind}', 1, '') RETURNING 0";
        // Not right after nothing, nor as an edit; right after the failed attempt it is allowed, but never twice in a row.
        Assert.Contains("automatic retry", Assert.Throws<SqliteException>(() => app.Scalar(Insert(3, "failed"))).Message);
        Assert.Contains("automatic retry", Assert.Throws<SqliteException>(() => app.Scalar(Insert(2, "done", "edited"))).Message);
        Assert.Equal(0, app.Scalar(Insert(2, "failed")));
        Assert.Contains("automatic retry", Assert.Throws<SqliteException>(() => app.Scalar(Insert(3, "pending"))).Message);
    }

    private static long[] Rounds(TestApp app, string where)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id FROM rounds WHERE {where} ORDER BY id";
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return [.. ids];
    }

    [Fact]
    public async Task Migration_0011_and_the_startup_repair_give_names_look_alikes_for_reserved_characters_number_duplicates_and_leave_played_turns_without_mechanics()
    {
        // A populated database from just before #13 (whatever migration came last before 0011).
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number < 11))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'One', 'en', 6, 'CODE0001', '2026-12-01T00:00:00Z', 'active'),
                       (2, 1, 'Two', 'en', 6, 'CODE0002', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO characters (id, adventure_id, user_id, name, hp, max_hp, created_at, updated_at) VALUES
                    (1, 1, NULL, 'Mal[[hp: Alice | -10]]', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (2, 1, NULL, 'Eve|n "the" <bold>', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (3, 1, NULL, 'Mira', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (4, 1, NULL, 'mira', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (5, 1, NULL, 'Mira', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (6, 2, NULL, 'Mira', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (7, 1, NULL, 'Mira (2)', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (8, 2, NULL, 'Jörg', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (9, 2, NULL, 'JÖRG', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (1, 1, 0, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (round_id, attempt, status, text, created_at) VALUES (1, 1, 'done', 'The opening.', '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        string Name(int id) => app.Text($"SELECT name FROM characters WHERE id = {id}")!;
        Assert.Equal("Mal［［hp: Alice ¦ -10］］", Name(1));
        Assert.Equal("Eve¦n ”the” ‹bold›", Name(2));
        // Duplicates are numbered at startup, compared as the server compares names (case in any script), never onto a name already taken.
        Assert.Equal(("Mira", "mira (3)", "Mira (4)", "Mira (2)"), (Name(3), Name(4), Name(5), Name(7)));
        Assert.Equal(("Mira", "Jörg", "JÖRG (2)"), (Name(6), Name(8), Name(9)));
        Assert.Equal(("[]", 0L), (app.Text("SELECT mechanics FROM dm_turns"), app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE mechanics_error IS NOT NULL")));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM characters WHERE dead = 1"));
    }

    [Fact]
    public async Task Migration_0015_writes_out_characters_without_a_player_keeps_the_others_playing_and_lets_only_unrevealed_actions_go()
    {
        // A populated database from just before #14 (schema version 14): a character played, one whose user was deleted, a round played and
        // one in its player phase, each with an action.
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number < 15))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'HOST', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z'),
                       (2, 'bob', 'BOB', 'x', 0, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'One', 'en', 4, 'CODE0001', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO adventure_players (adventure_id, user_id, joined_at) VALUES (1, 2, '2026-12-01T00:00:00Z');
                INSERT INTO characters (id, adventure_id, user_id, name, hp, max_hp, created_at, updated_at) VALUES
                    (1, 1, 2, 'Mira', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z'),
                    (2, 1, NULL, 'Ghost', 10, 10, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (1, 1, 0, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (1, 1, 1, 'done', 'The opening.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 1, final_at = '2026-12-01T00:00:00Z' WHERE id = 1;
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (2, 1, 1, '2026-12-01T00:00:00Z');
                INSERT INTO actions (id, round_id, character_id, character_name, kind, text, created_at, updated_at)
                VALUES (1, 2, 1, 'Mira', 'action', 'Mira rows.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO rolls (id, round_id, dm_turn_id, check_index, character_id, character_name, attribute, difficulty, modifier, die, total, success, rolled_at)
                VALUES (1, 2, 1, 0, 1, 'Mira', 'Agility', 13, 2, 12, 14, 1, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (2, 2, 1, 'done', 'Waves.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 2, final_at = '2026-12-01T00:00:00Z' WHERE id = 2;
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (3, 1, 2, '2026-12-01T00:00:00Z');
                INSERT INTO actions (id, round_id, character_id, character_name, kind, text, created_at, updated_at)
                VALUES (2, 3, 1, 'Mira', 'action', 'Mira rests.', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO rolls (id, round_id, dm_turn_id, check_index, character_id, character_name, attribute, difficulty, modifier, die, total, success, rolled_at)
                VALUES (2, 3, 2, 0, 1, 'Mira', 'Agility', 13, 2, 3, 5, 0, '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        Assert.Equal("playing", app.Text("SELECT status FROM characters WHERE id = 1"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM characters WHERE id = 1 AND (departure IS NOT NULL OR left_round IS NOT NULL OR joined_round IS NOT NULL)"));
        Assert.Equal(("written_out", "deleted"), (app.Text("SELECT status FROM characters WHERE id = 2"), app.Text("SELECT departure FROM characters WHERE id = 2")));
        // The DM was never told about the deleted user's character, and is not now.
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM characters WHERE left_round IS NOT NULL"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM adventure_blocks"));
        // Only one current character per player: the written-out Ghost frees nobody's place, and a second current one for bob is refused.
        Assert.Throws<SqliteException>(() => app.Scalar(
            "INSERT INTO characters (adventure_id, user_id, name, hp, max_hp, created_at, updated_at) VALUES (1, 2, 'Nell', 10, 10, '', '') RETURNING id"));
        // The action of the open round may go (its player left), the revealed one never.
        Assert.Contains("never deleted", Assert.Throws<SqliteException>(() => app.Scalar("DELETE FROM actions WHERE id = 1 RETURNING id")).Message);
        Assert.Equal(2, app.Scalar("DELETE FROM actions WHERE id = 2 RETURNING id"));
        // Rolls likewise: the revealed one stays, the open round's may go.
        Assert.Contains("never deleted", Assert.Throws<SqliteException>(() => app.Scalar("DELETE FROM rolls WHERE id = 1 RETURNING id")).Message);
        Assert.Equal(2, app.Scalar("DELETE FROM rolls WHERE id = 2 RETURNING id"));
    }

    [Fact]
    public async Task Migration_0017_keeps_every_turn_final_job_and_its_id_and_lets_a_job_be_skipped()
    {
        // A database from just before #30: jobs done, given up, waiting for a retry and running, and a later one deleted (a rebuild deletes
        // jobs), so ids went past the rows.
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number < 17))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'One', 'en', 6, 'CODE0001', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (1, 1, 0, '2026-12-01T00:00:00Z'), (2, 1, 1, '2026-12-01T00:00:00Z'),
                    (3, 1, 2, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (1, 1, 1, 'done', 'The opening.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 1, final_at = '2026-12-01T00:00:00Z' WHERE id = 1;
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (2, 2, 1, 'done', 'Round one.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 2, final_at = '2026-12-01T00:00:00Z' WHERE id = 2;
                INSERT INTO turn_final_jobs (id, adventure_id, round_id, round, hook, state, attempts, last_error, created_at, finished_at) VALUES
                    (4, 1, 1, 0, 'mechanics', 'done', 1, NULL, '2026-12-01T00:00:00Z', '2026-12-01T00:00:01Z'),
                    (5, 1, 1, 0, 'archivist', 'failed', 8, 'archivist_invalid', '2026-12-01T00:00:00Z', '2026-12-01T00:10:00Z'),
                    (9, 1, 2, 1, 'archivist', 'pending', 0, NULL, '2026-12-01T00:00:00Z', NULL);
                DELETE FROM turn_final_jobs WHERE id = 9;
                INSERT INTO turn_final_jobs (id, adventure_id, round_id, round, hook, state, attempts, last_error, next_attempt_at, running_since, created_at) VALUES
                    (6, 1, 2, 1, 'legacy', 'pending', 2, 'hook_failed', '2026-12-01T00:20:00Z', NULL, '2026-12-01T00:00:00Z'),
                    (7, 1, 2, 1, 'archivist', 'running', 1, NULL, NULL, '2026-12-01T00:15:00Z', '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        // Every row kept with its id and state (the running one was taken back to pending at startup, as after any stop; it waits behind round
        // 0's given-up job, and job 6 of a hook no longer registered waits too), none retried yet.
        Assert.Equal("4 mechanics done 1 0 | 5 archivist failed 8 0 archivist_invalid | 6 legacy pending 2 0 hook_failed 2026-12-01T00:20:00Z"
            + " | 7 archivist pending 1 0",
            app.Text("""
                SELECT group_concat(id || ' ' || hook || ' ' || state || ' ' || attempts || ' ' || retry_base || COALESCE(' ' || last_error, '')
                    || COALESCE(' ' || next_attempt_at, ''), ' | ') FROM (SELECT * FROM turn_final_jobs ORDER BY id)
                """));
        app.Scalar("UPDATE turn_final_jobs SET state = 'skipped' WHERE id = 5 RETURNING id");
        Assert.Equal(10, app.Scalar("INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at) VALUES (1, 2, 1, 'other', 'now') RETURNING id"));
        // A job still belongs to a final round, and its state to the known ones.
        Assert.Contains("final DM turn", Assert.Throws<SqliteException>(() =>
            app.Scalar("INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at) VALUES (1, 3, 2, 'archivist', 'now') RETURNING id")).Message);
        Assert.Throws<SqliteException>(() => app.Scalar("UPDATE turn_final_jobs SET state = 'forgotten' WHERE id = 4 RETURNING id"));
        Assert.Equal(1, app.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'turn_final_jobs_open'"));
        // The rebuilt table still goes with its adventure (foreign key cascade).
        Assert.Equal(5, app.Scalar("SELECT COUNT(*) FROM turn_final_jobs"));
        Assert.Equal(1, app.Scalar("PRAGMA foreign_keys = ON; DELETE FROM adventures WHERE id = 1 RETURNING id"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM turn_final_jobs"));
    }

    [Fact]
    public async Task Migration_0020_adds_the_chapter_tables_to_a_populated_database_and_closes_no_chapter_of_the_rounds_played_before()
    {
        // A database from just before #21: an adventure with rounds 0 to 2 final and archived, round 1 marked as ending a scene, its jobs done.
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number < 20))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Execute(connection, reader.ReadToEnd());
                Execute(connection, $"PRAGMA user_version = {number};");
            }
            Execute(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'One', 'en', 6, 'CODE0001', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO rounds (id, adventure_id, number, created_at) VALUES (1, 1, 0, '2026-12-01T00:00:00Z'), (2, 1, 1, '2026-12-01T00:00:00Z'),
                    (3, 1, 2, '2026-12-01T00:00:00Z'), (4, 1, 3, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (1, 1, 1, 'done', 'The opening.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 1, final_at = '2026-12-01T00:00:00Z' WHERE id = 1;
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (2, 2, 1, 'done', 'Round one.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 2, final_at = '2026-12-01T00:00:00Z' WHERE id = 2;
                INSERT INTO dm_turns (id, round_id, attempt, status, text, created_at) VALUES (3, 3, 1, 'done', 'Round two.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = 3, final_at = '2026-12-01T00:00:00Z' WHERE id = 3;
                INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, archived_at) VALUES
                    (1, 1, 0, 1, 0, '2026-12-01T00:00:00Z'), (2, 1, 1, 2, 1, '2026-12-01T00:00:00Z'), (3, 1, 2, 3, 0, '2026-12-01T00:00:00Z');
                INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at) VALUES
                    (1, 1, 0, 'round_summary', 'The tide turned.', 3, 'public', '2026-12-01T00:00:00Z'),
                    (1, 2, 1, 'round_summary', 'Mira left the harbour.', 4, 'public', '2026-12-01T00:00:00Z');
                INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, state, attempts, created_at, finished_at) VALUES
                    (1, 1, 0, 'archivist', 'done', 1, '2026-12-01T00:00:00Z', '2026-12-01T00:00:01Z'),
                    (1, 2, 1, 'archivist', 'done', 1, '2026-12-01T00:00:00Z', '2026-12-01T00:00:01Z'),
                    (1, 3, 2, 'archivist', 'done', 1, '2026-12-01T00:00:00Z', '2026-12-01T00:00:01Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        // The memory is kept as it was; the rounds played before get no chapter and no chapters job (a rebuild closes their chapters).
        Assert.Equal(3, app.Scalar("SELECT COUNT(*) FROM round_archives"));
        // No secret guard had read them (migration 0022).
        Assert.Equal(3, app.Scalar("SELECT COUNT(*) FROM round_archives WHERE withheld = ''"));
        Assert.Equal(2, app.Scalar("SELECT COUNT(*) FROM memories"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM chapters") + app.Scalar("SELECT COUNT(*) FROM synopses") + app.Scalar("SELECT COUNT(*) FROM chapter_ends"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'chapters'"));
        // A chapter ends with a final round, never overlaps another and keeps its rounds; a synopsis keeps its text.
        Assert.Equal(1, app.Scalar("""
            INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
            VALUES (1, 0, 1, 'scene', 'A chapter.', 2, 'now') RETURNING id
            """));
        Assert.Contains("final round", Assert.Throws<SqliteException>(() => app.Scalar("""
            INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
            VALUES (1, 2, 3, 'fallback', '', 0, 'now') RETURNING id
            """)).Message);
        Assert.Contains("overlap", Assert.Throws<SqliteException>(() => app.Scalar("""
            INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
            VALUES (1, 1, 2, 'fallback', '', 0, 'now') RETURNING id
            """)).Message);
        Assert.Contains("keeps its rounds", Assert.Throws<SqliteException>(() => app.Scalar("UPDATE chapters SET last_round = 2 RETURNING id")).Message);
        Assert.Throws<SqliteException>(() => app.Scalar("UPDATE chapters SET closed_by = 'forgotten' RETURNING id"));
        Assert.Equal(1, app.Scalar("INSERT INTO synopses (adventure_id, through_round, chapters, text, created_at) VALUES (1, 1, 1, 'So far.', 'now') RETURNING id"));
        Assert.Contains("history", Assert.Throws<SqliteException>(() => app.Scalar("UPDATE synopses SET text = 'Other.' RETURNING id")).Message);
        Assert.Equal(1, app.Scalar("UPDATE synopses SET pinned = 1 RETURNING id"));
        // They go with their adventure.
        Assert.Equal(1, app.Scalar("PRAGMA foreign_keys = ON; DELETE FROM adventures WHERE id = 1 RETURNING id"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM chapters") + app.Scalar("SELECT COUNT(*) FROM synopses"));
    }

    [Fact]
    public void The_embedded_scripts_are_numbered_from_1_without_gaps()
    {
        var numbers = Migrator.Scripts().Select(s => s.Number).ToList();

        Assert.Equal(Enumerable.Range(1, numbers.Count), numbers);
    }

    [Theory]
    [InlineData(new[] { 1, 2, 4 }, "Migration script 3 is missing: the scripts must be numbered 1 to N without gaps.")]
    [InlineData(new[] { 2, 3 }, "Migration script 1 is missing: the scripts must be numbered 1 to N without gaps.")]
    [InlineData(new[] { 1, 2, 2, 3 }, "Two migration scripts share the number 2.")]
    public void Scripts_with_a_gap_or_a_duplicate_stop_the_server_from_starting(int[] numbers, string message) =>
        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => Migrator.CheckNumbering(numbers)).Message);
}
