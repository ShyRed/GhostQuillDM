using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The edit window across a server restart (ADR-0017): a window open at the stop stays open, a turn's hooks run exactly once even if
/// the stop came between the turn becoming final and its hooks, and a regeneration cut short fails without touching the turn.
/// </summary>
public sealed class EditWindowRecoveryTests : IDisposable
{
    private const string Opening = "The tide turns.";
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

    /// <summary>
    /// The server with <paramref name="hook"/> beside the mechanics, but without the Archivist: its pass of round 0 runs in the background and, when
    /// the first server stops in the middle of it, resumes at the next start and races the job under test there (and, since #19, the DM turn of
    /// round 1 waits for it). These tests are about the outbox across a stop, so only hooks that finish inside their job take part.
    /// </summary>
    private TestApp App(RecordingFinalHook hook) => new(dataDirectory: _directory, services: s =>
    {
        TestApp.WithoutArchivist(s);
        s.AddSingleton<ITurnFinalHook>(hook);
    });

    /// <summary>
    /// Plays until round <paramref name="round"/>'s DM turn is written and in its edit window (round 1 by default), runs
    /// <paramref name="then"/>, then stops the server.
    /// </summary>
    private async Task<long> InEditWindowBeforeAStop(FakeLlmServer llm, RecordingFinalHook hook, Func<Table, Task>? then = null, int round = 1)
    {
        using var before = App(hook);
        await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        if (round == 1)
        {
            await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
            await table.WaitForPhaseAsync(2, "players");
        }
        if (then is not null)
        {
            await then(table);
        }
        return table.Id;
    }

    private static async Task<HttpClient> SignedIn(TestApp app, string username)
    {
        var client = app.Browser();
        (await client.Login(username)).EnsureSuccessStatusCode();
        return client;
    }

    [Fact]
    public async Task A_window_open_at_a_stop_stays_open_and_the_first_action_after_it_makes_the_turn_final_once()
    {
        await using var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var first = new RecordingFinalHook();
        var id = await InEditWindowBeforeAStop(llm, first);
        Assert.Equal([0], first.Finals.Select(f => f.Round));

        var second = new RecordingFinalHook();
        using (var after = App(second))
        {
            var bob = await SignedIn(after, "bob");
            var view = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
            Assert.Equal(new EditWindowRow(1, 1, "generated"), view.EditWindow);
            Assert.Empty(second.Finals);

            Assert.Equal(HttpStatusCode.OK, (await bob.PutAsJsonAsync($"/api/adventures/{id}/action", new { round = 2, text = "Mira jumps." })).StatusCode);

            var final = Assert.Single(second.Finals);
            Assert.Equal((1, 1, "Round one."), (final.Round, final.Attempt, final.Text));
        }

        var third = new RecordingFinalHook();
        using (var again = App(third))
        {
            (await again.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
            Assert.Empty(third.Finals);
        }
    }

    [Fact]
    public async Task A_turn_made_final_just_before_a_stop_gets_its_job_run_at_the_next_start_once()
    {
        await using var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var id = await InEditWindowBeforeAStop(llm, new RecordingFinalHook());
        // The command that closed the window committed its mark and its job, and the server stopped before the job ran.
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE rounds SET final_at = '2026-12-20T00:00:00Z',
                    final_dm_turn_id = (SELECT id FROM dm_turns WHERE round_id = rounds.id AND status = 'done')
                WHERE adventure_id = $id AND number = 1;
                INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, created_at)
                SELECT adventure_id, id, number, 'recording', '2026-12-20T00:00:00Z' FROM rounds WHERE adventure_id = $id AND number = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(2, command.ExecuteNonQuery());
        }

        var hook = new RecordingFinalHook();
        using (var after = App(hook))
        {
            (await after.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
            // The outbox resumes the job at startup, in the background: wait for its outcome in the database (done, or given up), with a bound
            // generous enough for a loaded machine, rather than for the hook within a fixed time.
            await PlayEvents.WaitUntilAsync(
                () => after.Text("SELECT state FROM turn_final_jobs WHERE adventure_id = $id AND hook = 'recording' AND round = 1", id) is "done" or "failed",
                "the resumed job's outcome", TimeSpan.FromSeconds(60));
            var final = Assert.Single(hook.Finals);
            Assert.Equal((id, 1, "Round one."), (final.AdventureId, final.Round, final.Text));
        }

        var again = new RecordingFinalHook();
        using (var later = App(again))
        {
            (await later.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
            Assert.Empty(again.Finals);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_regeneration_cut_short_by_a_stop_fails_as_interrupted_and_the_turn_before_it_stays_in_its_edit_window(int round)
    {
        var arrived = new TaskCompletionSource();
        Func<HttpContext, Task> hang = async context =>
        {
            arrived.TrySetResult();
            await StreamThenStall(Delta("Partial "))(context);
        };
        await using var llm = await FakeLlmServer.StartAsync(round == 0
            ? Sequence(Reply("The bible."), Reply(Opening), hang)
            : Sequence(Reply("The bible."), Reply(Opening), Reply("Round one."), hang));
        var id = await InEditWindowBeforeAStop(llm, new RecordingFinalHook(), async table =>
        {
            Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(round)).StatusCode);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }, round);

        var hook = new RecordingFinalHook();
        using var after = App(hook);
        var alice = await SignedIn(after, "alice");
        var view = (await alice.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
        await using var feed = await FeedStream.OpenAsync(alice, id);
        var (failed, _) = await feed.UntilAsync("dm_turn_failed");

        Assert.Equal(("players", round + 1, new EditWindowRow(round, 1, "generated")), (view.Phase, view.Round, view.EditWindow));
        Assert.Equal(("interrupted", true), (failed.Data<DmTurnFailedRow>().Error, failed.Data<DmTurnFailedRow>().Regeneration));
        Assert.Equal("active", after.Text("SELECT state FROM adventures WHERE id = $id", id));
        Assert.Equal(0, after.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'"));
        Assert.Empty(hook.Finals);
    }
}
