using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The mechanics of a final DM turn (#13) ride the durable "turn final" outbox (ADR-0017): a job cut short by a stop runs at the next start,
/// and its effect happens exactly once however often the server restarts.
/// </summary>
public sealed class MechanicsRecoveryTests : IDisposable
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

    private static string? JobState(TestApp app) => app.Text("SELECT state FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1");

    private static long Hp(TestApp app) => app.Scalar("SELECT hp FROM characters WHERE name = 'Mira'");

    [Fact]
    public async Task A_mechanics_job_cut_short_by_a_stop_applies_at_the_next_start_and_never_twice()
    {
        // The first server's "mechanics" hook starts work for round 1 that never ends, as if the server stopped while the job ran.
        var stalled = new RecordingFinalHook(MechanicsHook.HookName)
        {
            Script = (turn, _, _) => Task.FromResult(turn.Round == 1 ? TurnFinalResult.Started : TurnFinalResult.Done),
        };
        using (var before = new TestApp(dataDirectory: _directory, services: s =>
        {
            s.RemoveAll<ITurnFinalHook>();
            s.AddSingleton<ITurnFinalHook>(stalled);
        }))
        {
            await using var table = await Table.CreateAsync(before, Sequence(Reply("SECRET-BIBLE"), Reply("The tide turns."),
                Reply("A wave hits.\n[[hp: Mira | -4]]\n[[item+: Mira | shell]]"), Reply("Round two.")));
            await table.StartOk();
            await table.WaitForPhaseAsync(1, "players");
            await table.ActOk(table.Bob, 1, "Mira wades in.");
            await table.WaitForPhaseAsync(2, "players");
            await table.ActOk(table.Bob, 2, "Mira climbs out.");
            await PlayEvents.WaitUntilAsync(() => JobState(before) == "running", "round 1's mechanics job to run");
            Assert.Equal(10, Hp(before));
        }

        using (var after = new TestApp(dataDirectory: _directory))
        {
            (await after.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
            await PlayEvents.WaitUntilAsync(() => JobState(after) == "done", "round 1's mechanics job after the restart");
            Assert.Equal(6, Hp(after));
            Assert.Equal(1, after.Scalar("SELECT COUNT(*) FROM character_items WHERE name = 'shell'"));
            Assert.Equal(1, after.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'mechanics_applied'"));
        }

        using var again = new TestApp(dataDirectory: _directory);
        (await again.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Equal(6, Hp(again));
        Assert.Equal(1, again.Scalar("SELECT COUNT(*) FROM character_items WHERE name = 'shell'"));
    }
}
