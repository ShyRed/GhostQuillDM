using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Turn final jobs that were given up (#30, ADR-0017): admins see them server-wide and on each adventure's row, and retry one (back to
/// pending with no tries counted) or skip it (marked skipped, so that hook's later rounds of the adventure run).
/// </summary>
public sealed class FailedJobTests : IDisposable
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

    private sealed record FailedJobRow(long Id, long AdventureId, string AdventureTitle, int Round, string Hook, string? Error, int Attempts, DateTimeOffset FailedAt);

    private sealed record AdminRow(long Id, string Title, int FailedJobs);

    /// <summary>The app with <paramref name="hook"/> as its only hook, giving a job up after its first failed try.</summary>
    private TestApp App(RecordingFinalHook hook) => new(
        dataDirectory: _directory,
        services: s =>
        {
            s.RemoveAll<ITurnFinalHook>();
            s.AddSingleton<ITurnFinalHook>(hook);
        },
        settings: new Dictionary<string, string>
        {
            ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.020",
            ["GhostQuill:TurnFinalMaxAttempts"] = "1",
        });

    /// <summary>A hook that fails round 0 with <c>not_ready</c> until <paramref name="ready"/> says otherwise, and is done for every other round.</summary>
    private static RecordingFinalHook FailingRoundZero(Func<bool> ready) => new()
    {
        Script = (turn, _, _) => Task.FromResult(turn.Round == 0 && !ready() ? TurnFinalResult.Failed("not_ready") : TurnFinalResult.Done),
    };

    /// <summary>
    /// A started adventure played to round 3's player phase, so rounds 0 and 1 are final (round 2's turn is still in its edit window): round 0's
    /// job was given up, and round 1's waits for it (bob plays Mira alone).
    /// </summary>
    private static async Task<Table> GivenUp(TestApp app)
    {
        var table = await Table.CreateAsync(app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), Reply("Round one."), Reply("Round two.")]));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira jumps.");
        await table.WaitForPhaseAsync(3, "players");
        await WaitForJob(app, 0, "failed");
        return table;
    }

    private static string? JobState(TestApp app, int round) => app.Text($"SELECT state FROM turn_final_jobs WHERE round = {round}");

    private static Task WaitForJob(TestApp app, int round, string state) =>
        PlayEvents.WaitUntilAsync(() => JobState(app, round) == state, $"round {round}'s job to be {state}");

    private static async Task<List<FailedJobRow>> FailedJobs(HttpClient admin) =>
        (await admin.GetFromJsonAsync<List<FailedJobRow>>("/api/admin/turn-final-jobs"))!;

    [Fact]
    public async Task Admins_see_a_given_up_job_server_wide_and_on_its_adventures_row()
    {
        var hook = FailingRoundZero(() => false);
        using var app = App(hook);
        await using var table = await GivenUp(app);

        var failed = Assert.Single(await FailedJobs(table.Admin));
        var rows = (await table.Admin.GetFromJsonAsync<List<AdminRow>>("/api/admin/adventures"))!;

        Assert.Equal((table.Id, "The Sunken Crown", 0, "recording", "not_ready", 1), (failed.AdventureId, failed.AdventureTitle, failed.Round, failed.Hook, failed.Error, failed.Attempts));
        Assert.True(failed.FailedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(1, Assert.Single(rows).FailedJobs);
        // The later round waits for it, as ADR-0017 holds it back; it is not given up itself.
        Assert.Equal("pending", JobState(app, 1));
        Assert.DoesNotContain(hook.Calls, c => c.Round > 0);
    }

    [Fact]
    public async Task Retrying_a_given_up_job_runs_it_again_from_no_tries_and_then_the_later_rounds()
    {
        var ready = false;
        var hook = FailingRoundZero(() => Volatile.Read(ref ready));
        using var app = App(hook);
        await using var table = await GivenUp(app);
        var job = Assert.Single(await FailedJobs(table.Admin));
        Volatile.Write(ref ready, true);

        var retried = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/retry", null);

        Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        await WaitForJob(app, 1, "done");
        Assert.Equal("done", JobState(app, 0));
        // One try after the reset: the earlier ones no longer count.
        Assert.Equal(1, app.Scalar("SELECT attempts FROM turn_final_jobs WHERE round = 0"));
        Assert.Equal([0, 1], hook.Finals.Select(f => f.Round));
        Assert.Empty(await FailedJobs(table.Admin));
        Assert.Equal(0, Assert.Single((await table.Admin.GetFromJsonAsync<List<AdminRow>>("/api/admin/adventures"))!).FailedJobs);
    }

    [Fact]
    public async Task A_retried_job_that_fails_again_is_given_up_again()
    {
        var hook = FailingRoundZero(() => false);
        using var app = App(hook);
        await using var table = await GivenUp(app);
        var job = Assert.Single(await FailedJobs(table.Admin));

        (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/retry", null)).EnsureSuccessStatusCode();

        await PlayEvents.WaitUntilAsync(() => hook.Calls.Count(c => c.Round == 0) == 2 && JobState(app, 0) == "failed", "the retry to fail");
        Assert.Equal(1, Assert.Single(await FailedJobs(table.Admin)).Attempts);
        Assert.Equal("pending", JobState(app, 1));
    }

    [Fact]
    public async Task Skipping_a_given_up_job_marks_it_skipped_and_lets_the_later_rounds_run_without_it()
    {
        var hook = FailingRoundZero(() => false);
        using var app = App(hook);
        await using var table = await GivenUp(app);
        var job = Assert.Single(await FailedJobs(table.Admin));

        var skipped = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null);

        Assert.Equal(HttpStatusCode.NoContent, skipped.StatusCode);
        await WaitForJob(app, 1, "done");
        Assert.Equal("skipped", JobState(app, 0));
        // Round 0's hook never ran again: its effect is never applied.
        Assert.Equal([1], hook.Finals.Select(f => f.Round));
        Assert.Single(hook.Calls, c => c.Round == 0);
        Assert.Empty(await FailedJobs(table.Admin));
    }

    [Fact]
    public async Task A_skipped_job_stays_skipped_across_a_restart()
    {
        var hook = FailingRoundZero(() => false);
        using (var app = App(hook))
        {
            await using var table = await GivenUp(app);
            var job = Assert.Single(await FailedJobs(table.Admin));
            (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null)).EnsureSuccessStatusCode();
            await WaitForJob(app, 1, "done");
        }

        var again = new RecordingFinalHook();
        using var restarted = App(again);
        (await restarted.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(200);

        Assert.Empty(again.Calls);
        Assert.Equal("skipped", JobState(restarted, 0));
    }

    [Fact]
    public async Task Only_a_given_up_job_can_be_retried_or_skipped()
    {
        var hook = FailingRoundZero(() => false);
        using var app = App(hook);
        await using var table = await GivenUp(app);
        var job = Assert.Single(await FailedJobs(table.Admin));
        var waiting = app.Scalar("SELECT id FROM turn_final_jobs WHERE round = 1");

        var retryWaiting = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{waiting}/retry", null);
        var skipWaiting = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{waiting}/skip", null);
        var unknown = await table.Admin.PostAsync("/api/admin/turn-final-jobs/9999/skip", null);
        (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null)).EnsureSuccessStatusCode();
        var skipTwice = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null);
        var retrySkipped = await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/retry", null);

        Assert.Equal(HttpStatusCode.Conflict, retryWaiting.StatusCode);
        Assert.Equal("job_not_failed", await retryWaiting.ErrorCode());
        Assert.Equal("job_not_failed", await skipWaiting.ErrorCode());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("job_not_failed", await skipTwice.ErrorCode());
        Assert.Equal("job_not_failed", await retrySkipped.ErrorCode());
        Assert.Equal("skipped", JobState(app, 0));
    }

    [Fact]
    public async Task Only_admins_list_retry_or_skip_given_up_jobs()
    {
        var hook = FailingRoundZero(() => false);
        using var app = App(hook);
        await using var table = await GivenUp(app);
        var job = Assert.Single(await FailedJobs(table.Admin));
        var anonymous = app.Browser();

        // The host and the player of the adventure are not admins.
        foreach (var user in new[] { table.Alice, table.Bob })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/turn-final-jobs")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/retry", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/turn-final-jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync($"/api/admin/turn-final-jobs/{job.Id}/skip", null)).StatusCode);
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/turn-final-jobs/{job.Id}/skip");
        crossOrigin.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Admin.SendAsync(crossOrigin)).StatusCode);
        Assert.Equal("failed", JobState(app, 0));
    }
}
