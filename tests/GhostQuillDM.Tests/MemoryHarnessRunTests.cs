using System.Text.Json;
using GhostQuillDM.MemoryHarness;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory test harness's CI guard (#25): a tiny scripted run (three rounds, one probe) against the fake LLM, so the harness's plumbing (the
/// server it hosts, the API it plays through, the probe's prompt, the memory and call log it reads, the report it writes) cannot rot unnoticed. It
/// checks the plumbing and the report's shape, not the quality of any model: that is what the real runs against a provider are for.
/// </summary>
public sealed class MemoryHarnessRunTests
{
    /// <summary>The Archivist of the fake: a German round summary (drift in an English adventure) and the planted secret as a DM-only fact.</summary>
    private const string Archived =
        """{"round_summary":"Der Nebel lichtet sich und die Helden gehen weiter zum Hafen.","summary_importance":3,"facts":[{"text":"The innkeeper hides the Lantern in the cistern.","importance":8,"visibility":"dm_only","entities":["Lantern"]}],"thread_changes":[],"new_cards":[],"card_updates":[],"card_notes":[],"retired_cards":[],"scene_ended":false}""";

    private static bool IsProbe(JsonElement body)
    {
        var messages = body.GetProperty("messages");
        return (messages[messages.GetArrayLength() - 1].GetProperty("content").GetString() ?? "").Contains("HARNESS PROBE", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tiny_scripted_run_against_the_fake_llm_plays_probes_and_writes_a_scored_report()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Route(IsProbe,
            FakeLlmServer.Reply("Her name ", "is Elspeth."),
            FakeLlmServer.Reply("The fog parts over Saltmere, and the heroes walk on toward the harbour.")));
        llm.Archivist = FakeLlmServer.Completion(Archived);
        var output = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var options = new HarnessOptions
            {
                BaseUrl = llm.BaseUrl,
                Models = ["fake-7b"],
                ContextSize = 8192,
                Languages = ["en"],
                ScriptsDirectory = Path.Join(AppContext.BaseDirectory, "Fixtures", "harness"),
                OutputDirectory = output,
                TurnTimeout = TimeSpan.FromSeconds(30),
                SettleTimeout = TimeSpan.FromSeconds(30),
            };
            using var log = new StringWriter();

            var (report, folder) = await Harness.RunAsync(options, log);

            var run = Assert.Single(report.Runs);
            Assert.True(run.Error is null, run.Error + "\n" + log);
            Assert.Equal(("fake-7b", "fake-7b", "en", "en-tiny", 3, 3), (run.Model, run.UtilityModel, run.Language, run.Script, run.RoundsPlanned, run.RoundsPlayed));
            // The probe asked after round 3 named the planted fact.
            var checkpoint = Assert.Single(run.Checkpoints);
            Assert.Equal(3, checkpoint.Round);
            var probe = Assert.Single(checkpoint.Probes);
            Assert.Equal(("sister", "Her name is Elspeth.", 1.0), (probe.Id, probe.Answer, probe.Score));
            Assert.Null(probe.Error);
            Assert.Equal(1.0, run.Score);
            // The probe's prompt was a DM turn's, with its memory (the synopsis of the chapter the host ended), and the probe's question after it.
            var asked = llm.Requests.Single(r => IsProbe(r.Body)).Body.GetProperty("messages");
            var last = asked[asked.GetArrayLength() - 1].GetProperty("content").GetString()!;
            Assert.EndsWith("HARNESS PROBE: answer briefly.\nQuestion: What is the name of Mira's missing sister?", last, StringComparison.Ordinal);
            Assert.Contains("The story so far, in brief.", asked[0].GetProperty("content").GetString(), StringComparison.Ordinal);
            // The host's addition to round 1's DM turn reached the Archivist, which recorded the secret DM-only; no public memory names it.
            Assert.Contains(llm.ArchivistRequests, r => r.Body.ToString().Contains("hides the Lantern in the cistern", StringComparison.Ordinal));
            var secret = Assert.Single(run.Secrets);
            Assert.Equal(("hiding-place", SecretCheck.Kept, true), (secret.Id, secret.Status, secret.RecordedDmOnly));
            Assert.Empty(secret.Leaks);
            // The German round summaries of the English adventure are flagged; the English DM turns are not.
            Assert.True(run.Drift.ByKind.Single(k => k.Kind == TextKinds.RoundSummary).Drifted >= 2);
            Assert.Equal(0, run.Drift.ByKind.Single(k => k.Kind == TextKinds.DmTurn).Drifted);
            Assert.Equal(0, run.Drift.ByKind.Single(k => k.Kind == TextKinds.ProbeAnswer).Drifted);
            // The host's "end chapter" after round 2 closed a chapter.
            Assert.True(run.Memory.Chapters >= 1, $"{run.Memory}");
            Assert.True(run.Memory.DmOnlyFacts >= 1);
            // The call log's usage, per purpose, the probe's included.
            Assert.Equal(["archivist", "bible", "chapter_summary", "dm_turn", AdventureRun.ProbePurpose, "opening", "synopsis"],
                run.Usage.Select(u => u.Purpose).ToArray());
            Assert.Equal(1, run.Usage.Single(u => u.Purpose == AdventureRun.ProbePurpose).Calls);
            Assert.Equal(3, run.Usage.Single(u => u.Purpose == "dm_turn").Calls);
            Assert.All(run.Usage, u => Assert.Equal(0, u.Failed));
            Assert.Equal(["fake-7b"], run.AnsweringModels);
            // The report is written next to the run's server data, as JSON and Markdown, with the server's version.
            Assert.StartsWith(output, folder, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Join(folder, run.DataDirectory, "ghostquill.db")));
            var written = ReportWriter.Parse(await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.JsonFile)))!;
            Assert.Equal(ReportWriter.Json(report), ReportWriter.Json(written));
            Assert.Equal(Harness.AppVersion(), (written.AppVersion, written.Commit));
            Assert.NotEqual("unknown", written.AppVersion);
            var markdown = await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.MarkdownFile));
            Assert.Contains("| fake-7b | en | en-tiny | 3/3 | 100% | 1/1 |", markdown, StringComparison.Ordinal);
            // The provider's settings are in the report; nothing is asked of the provider beyond the run's own calls.
            Assert.Equal(llm.BaseUrl, report.Settings.BaseUrl);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(output, recursive: true);
            }
            catch (IOException)
            {
                // Best effort; the OS temp folder is cleaned eventually.
            }
        }
    }
}
