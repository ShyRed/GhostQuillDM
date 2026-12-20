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

        Assert.Equal(7, app.Scalar("PRAGMA user_version"));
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
}
