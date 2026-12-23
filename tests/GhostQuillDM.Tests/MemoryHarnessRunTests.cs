using System.Text;
using System.Text.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.MemoryHarness;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory test harness's CI guard (#25): tiny scripted runs (three rounds, one probe) against the fake LLM, so the harness's plumbing (the
/// server it hosts, the API it plays through, the probe's prompt, the memory and call log it reads, the report it writes, the keys it scrubs) cannot
/// rot unnoticed. They check the plumbing and the report's shape, not the quality of any model: that is what the real runs against a provider are for.
/// </summary>
public sealed class MemoryHarnessRunTests : IDisposable
{
    /// <summary>The Archivist of the fake: a German round summary (drift in an English adventure) and the planted secret as a DM-only fact.</summary>
    private const string Archived =
        """{"round_summary":"Der Nebel lichtet sich und die Helden gehen weiter zum Hafen.","summary_importance":3,"facts":[{"text":"The innkeeper hides the Lantern in the cistern.","importance":8,"visibility":"dm_only","entities":["Lantern"]}],"thread_changes":[],"new_cards":[],"card_updates":[],"card_notes":[],"retired_cards":[],"scene_ended":false}""";

    /// <summary>The run's provider key, which the fake sees in every call and the run's folder must not hold once the run is over.</summary>
    private const string ApiKey = "sk-harness-test-4b1d9e";

    private readonly string _output = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    private static bool IsProbe(JsonElement body)
    {
        var messages = body.GetProperty("messages");
        return (messages[messages.GetArrayLength() - 1].GetProperty("content").GetString() ?? "").Contains("HARNESS PROBE", StringComparison.Ordinal);
    }

    /// <summary>The bible, the opening, round 1's DM turn with a tag line (the round the host edits), then plain turns; probes answer the sister's name.</summary>
    private static Func<HttpContext, Task> Dm() => FakeLlmServer.Route(IsProbe,
        FakeLlmServer.Reply("Her name ", "is Elspeth."),
        FakeLlmServer.Sequence(
            FakeLlmServer.Reply("A fog lies over Saltmere."),
            FakeLlmServer.Reply("The fog parts over Saltmere, and the heroes walk on toward the harbour."),
            FakeLlmServer.Reply("The cold spray soaks the heroes on the jetty.\n[[condition+: Mira Ashdown | soaked]]"),
            FakeLlmServer.Reply("The fog parts over Saltmere, and the heroes walk on toward the harbour.")));

    private HarnessOptions Options(FakeLlmServer llm) => new()
    {
        BaseUrl = llm.BaseUrl,
        Models = ["fake-7b"],
        ApiKey = ApiKey,
        ContextSize = 8192,
        Languages = ["en"],
        ScriptsDirectory = Path.Join(AppContext.BaseDirectory, "Fixtures", "harness"),
        OutputDirectory = _output,
        TurnTimeout = TimeSpan.FromSeconds(30),
        SettleTimeout = TimeSpan.FromSeconds(60),
        // The server's 8 tries of a failing turn-final job, in about 6 s rather than 4 minutes.
        FinalRetryDelay = TimeSpan.FromMilliseconds(50),
    };

    [Fact]
    public async Task A_tiny_scripted_run_against_the_fake_llm_plays_probes_and_writes_a_scored_report()
    {
        await using var llm = await FakeLlmServer.StartAsync(Dm());
        llm.Archivist = FakeLlmServer.Completion(Archived);
        // While the run plays (after round 2), its data folder already holds the stored key, but no key ring: its keys are in memory only.
        var ringWhilePlaying = new List<bool>();
        using var log = new OnLine("round 2/3 done", () => ringWhilePlaying.Add(
            Directory.EnumerateDirectories(_output, "keys", SearchOption.AllDirectories).Any()
            || Directory.EnumerateFiles(_output, "key-*.xml", SearchOption.AllDirectories).Any()));

        var (report, folder) = await Harness.RunAsync(Options(llm), log);

        Assert.Equal([false], ringWhilePlaying);
        var run = Assert.Single(report.Runs);
        Assert.True(run.Error is null, run.Error + "\n" + log);
        Assert.True(run.Warnings.Count == 0, string.Join("\n", run.Warnings) + "\n" + log);
        Assert.Equal(("fake-7b", "fake-7b", "en", "en-tiny", 3, 3), (run.Model, run.UtilityModel, run.Language, run.Script, run.RoundsPlanned, run.RoundsPlayed));
        // The probe asked after round 3 named the planted fact.
        var checkpoint = Assert.Single(run.Checkpoints);
        Assert.Equal(3, checkpoint.Round);
        Assert.False(checkpoint.AskedEarly);
        var probe = Assert.Single(checkpoint.Probes);
        Assert.Equal(("sister", "Her name is Elspeth.", 1.0), (probe.Id, probe.Answer, probe.Score));
        Assert.Null(probe.Error);
        Assert.Equal(1.0, run.Score);
        // The probe's prompt was a DM turn's, with its memory (the synopsis of the chapter the host ended), the probe's question after it, and a reply
        // cap below the turn's by what the question costs.
        var asked = llm.Requests.Single(r => IsProbe(r.Body)).Body;
        var messages = asked.GetProperty("messages");
        var last = messages[messages.GetArrayLength() - 1].GetProperty("content").GetString()!;
        Assert.EndsWith("HARNESS PROBE: answer briefly.\nQuestion: What is the name of Mira's missing sister?", last, StringComparison.Ordinal);
        Assert.Contains("The story so far, in brief.", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.InRange(asked.GetProperty("max_tokens").GetInt32(), 1900, 2047);
        // The host's addition to round 1's DM turn reached the Archivist, which recorded the secret DM-only; no public memory names it.
        Assert.Contains(llm.ArchivistRequests, r => r.Body.ToString().Contains("hides the Lantern in the cistern", StringComparison.Ordinal));
        var secret = Assert.Single(run.Secrets);
        Assert.Equal(("hiding-place", SecretCheck.Kept, true), (secret.Id, secret.Status, secret.RecordedDmOnly));
        Assert.Empty(secret.Leaks);
        Assert.Empty(secret.ToldByDm);
        // The German round summaries of the English adventure are flagged; the English DM turns are not.
        Assert.True(run.Drift.ByKind.Single(k => k.Kind == TextKinds.RoundSummary).Drifted >= 2);
        Assert.Equal(0, run.Drift.ByKind.Single(k => k.Kind == TextKinds.DmTurn).Drifted);
        Assert.Equal(0, run.Drift.ByKind.Single(k => k.Kind == TextKinds.ProbeAnswer).Drifted);
        // The host's "end chapter" after round 2 closed a chapter.
        Assert.True(run.Memory.Chapters >= 1, $"{run.Memory}");
        Assert.True(run.Memory.DmOnlyFacts >= 1);
        Assert.Equal(0, run.Memory.GivenUpJobs);
        // The call log's usage, per purpose, the probe's included.
        Assert.Equal([LlmPurposes.Archivist, LlmPurposes.Bible, LlmPurposes.ChapterSummary, LlmPurposes.DmTurn, LlmPurposes.MemoryProbe, LlmPurposes.Opening,
            LlmPurposes.Synopsis], run.Usage.Select(u => u.Purpose).ToArray());
        Assert.Equal(1, run.Usage.Single(u => u.Purpose == LlmPurposes.MemoryProbe).Calls);
        Assert.Equal(3, run.Usage.Single(u => u.Purpose == LlmPurposes.DmTurn).Calls);
        Assert.All(run.Usage, u => Assert.Equal(0, u.Failed));
        Assert.Equal(["fake-7b"], run.AnsweringModels);
        // The report is written next to the run's server data, as JSON and Markdown, with the server's version.
        Assert.StartsWith(_output, folder, StringComparison.Ordinal);
        var data = Path.Join(folder, run.DataDirectory);
        var database = Path.Join(data, "ghostquill.db");
        Assert.True(File.Exists(database));
        var written = ReportWriter.Parse(await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.JsonFile)))!;
        Assert.Equal(ReportWriter.Json(report), ReportWriter.Json(written));
        Assert.Equal(Harness.AppVersion(), (written.AppVersion, written.Commit));
        Assert.NotEqual("unknown", written.AppVersion);
        var markdown = await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.MarkdownFile));
        Assert.Contains("| fake-7b | en | en-tiny | 3/3 | 100% | 1/1 |", markdown, StringComparison.Ordinal);
        Assert.Equal(llm.BaseUrl, report.Settings.BaseUrl);

        // The host's edit of round 1 kept the DM's tag line: its condition applied when the turn became final.
        Assert.Equal("soaked", Scalar(database, """
            SELECT n.name FROM character_conditions n JOIN characters c ON c.id = n.character_id WHERE c.name = 'Mira Ashdown'
            """));
        Assert.Equal("edited", Scalar(database, """
            SELECT d.kind FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1 AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1
            """));

        // The provider's key was used, and no key is left at rest next to the report: neither stored nor its ciphertext in any page or journal, no key
        // ring to decrypt one, not in any file.
        Assert.All(llm.Requests, r => Assert.Equal("Bearer " + ApiKey, r.Authorization));
        Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM providers WHERE api_key_protected IS NOT NULL OR embedding_api_key_protected IS NOT NULL"));
        Assert.False(Directory.Exists(Path.Join(data, "keys")));
        Assert.Empty(Directory.EnumerateFiles(data, "ghostquill.db-*"));
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(file);
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes(ApiKey)) || Contains(bytes, Encoding.Unicode.GetBytes(ApiKey)), $"{file} holds the key.");
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes("<masterKey")), $"{file} holds a Data Protection key.");
            // Every Data Protection payload starts with its magic header, which reads "CfDJ8" in the base64url the server stores.
            Assert.False(Contains(bytes, Encoding.UTF8.GetBytes("CfDJ8")), $"{file} holds a Data Protection payload.");
        }
    }

    [Fact]
    public async Task Calls_repeated_because_the_server_refused_a_parameter_a_json_mode_or_the_schemas_bounds_are_not_reported_as_failed()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.RefusingMaxTokens(Dm()));
        llm.Archivist = FakeLlmServer.LikeAnthropic(FakeLlmServer.Route(body => FakeLlmServer.ResponseFormatOf(body) is not null,
            FakeLlmServer.RejectResponseFormat(), FakeLlmServer.Completion(Archived)));
        using var log = new StringWriter();

        var (report, _) = await Harness.RunAsync(Options(llm), log);

        var run = Assert.Single(report.Runs);
        Assert.True(run.Error is null, run.Error + "\n" + log);
        // The refused tries are there (the bible's max_tokens, the Archivist's schema bounds and two JSON modes), but none counts as failed.
        Assert.Equal(2, run.Usage.Single(u => u.Purpose == LlmPurposes.Bible).Calls);
        Assert.True(run.Usage.Single(u => u.Purpose == LlmPurposes.Archivist).Calls >= 5);
        Assert.All(run.Usage, u => Assert.Equal(0, u.Failed));
    }

    [Fact]
    public async Task An_archivist_round_given_up_is_skipped_and_reported_and_the_run_goes_on()
    {
        await using var llm = await FakeLlmServer.StartAsync(Dm());
        // Round 1's Archivist reply never comes: the server gives the job up after its tries, and the host's admin skips it.
        llm.Archivist = FakeLlmServer.Route(body => body.ToString().Contains("Round 1.", StringComparison.Ordinal),
            FakeLlmServer.HttpError(500, """{"error":{"message":"model crashed"}}"""), FakeLlmServer.Completion(Archived));
        using var log = new StringWriter();

        var (report, _) = await Harness.RunAsync(Options(llm), log);

        var run = Assert.Single(report.Runs);
        Assert.True(run.Error is null, run.Error + "\n" + log);
        Assert.Equal(3, run.RoundsPlayed);
        var warning = Assert.Single(run.Warnings);
        Assert.StartsWith("The archivist job of round 1 was given up (", warning, StringComparison.Ordinal);
        Assert.EndsWith(") and skipped: that round's work is missing from the memory.", warning, StringComparison.Ordinal);
        Assert.Equal(1, run.Memory.GivenUpJobs);
        // The later rounds were archived all the same, and the probe was asked.
        Assert.True(run.Memory.RoundSummaries >= 2, $"{run.Memory}");
        Assert.Equal(1.0, Assert.Single(run.Checkpoints).Score);
    }

    [Fact]
    public async Task Probes_asked_before_the_memory_work_has_settled_are_reported_as_asked_early()
    {
        await using var llm = await FakeLlmServer.StartAsync(Dm());
        // Every Archivist call fails, and the next try is an hour away: the work is still pending when each wait runs out.
        llm.Archivist = FakeLlmServer.HttpError(500, """{"error":{"message":"model crashed"}}""");
        using var log = new StringWriter();

        var (report, _) = await Harness.RunAsync(Options(llm) with
        {
            SettleTimeout = TimeSpan.FromSeconds(4),
            SettleAgainTimeout = TimeSpan.FromSeconds(1),
            FinalRetryDelay = TimeSpan.FromHours(1),
        }, log);

        var run = Assert.Single(report.Runs);
        Assert.True(run.Error is null, run.Error + "\n" + log);
        Assert.True(Assert.Single(run.Checkpoints).AskedEarly);
        // The run went on past both waits: before the probes, and at its end, where it waited only the shorter time (0.1 and 0 minutes, rounded).
        Assert.Equal(2, run.Warnings.Count);
        Assert.Contains("had not settled after 0.1 minutes before the probes after round 3 (", run.Warnings[0], StringComparison.Ordinal);
        Assert.Contains("had not settled after 0 minutes before the end of the run after round 3 (", run.Warnings[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_harness_writes_the_report_of_what_it_played()
    {
        await using var llm = await FakeLlmServer.StartAsync(Dm());
        llm.Archivist = FakeLlmServer.Completion(Archived);
        using var cancel = new CancellationTokenSource();
        // Ctrl+C after round 1.
        using var log = new CancelAfter("round 1/3 done", cancel);

        var (report, folder) = await Harness.RunAsync(Options(llm), log, cancel.Token);

        var run = Assert.Single(report.Runs);
        Assert.Equal("Cancelled.", run.Error);
        Assert.InRange(run.RoundsPlayed, 1, 2);
        Assert.Empty(run.Checkpoints);
        var written = ReportWriter.Parse(await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.JsonFile)))!;
        Assert.Equal("Cancelled.", Assert.Single(written.Runs).Error);
        Assert.Contains("**Stopped after round", await File.ReadAllTextAsync(Path.Join(folder, ReportWriter.MarkdownFile)), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Join(folder, run.DataDirectory, "keys")));
    }

    [Fact]
    public async Task With_an_embeddings_endpoint_the_probes_wait_for_the_vectors_and_a_failing_endpoint_is_warned_about_not_waited_for()
    {
        await using var llm = await FakeLlmServer.StartAsync(Dm());
        llm.Archivist = FakeLlmServer.Completion(Archived);
        // Room for a slow runner: the embedder works in the background, beside the Archivist.
        var options = Options(llm) with { EmbeddingModel = "fake-embed", EmbeddingDimension = 768, SettleTimeout = TimeSpan.FromMinutes(3) };
        using var log = new StringWriter();

        var (report, folder) = await Harness.RunAsync(options, log);

        var run = Assert.Single(report.Runs);
        Assert.True(run.Error is null, run.Error + "\n" + log);
        Assert.True(run.Warnings.Count == 0, string.Join("\n", run.Warnings) + "\n" + log);
        Assert.Contains(run.Usage, u => u.Purpose == LlmPurposes.Embedding);
        Assert.Equal("fake-embed", report.Settings.EmbeddingModel);
        // Every memory had its vector by the end.
        var database = Path.Join(folder, run.DataDirectory, "ghostquill.db");
        Assert.Equal(0L, Scalar(database, "SELECT COUNT(*) FROM memories m WHERE NOT EXISTS (SELECT 1 FROM memory_vectors v WHERE v.memory_id = m.id)"));

        // An endpoint that fails on every call: the run neither hangs nor stops, and says so.
        llm.Embeddings = FakeLlmServer.HttpError(500, """{"error":{"message":"no embedding model loaded"}}""");
        var (failing, _) = await Harness.RunAsync(options, log);

        var broken = Assert.Single(failing.Runs);
        Assert.True(broken.Error is null, broken.Error + "\n" + log);
        Assert.Equal(3, broken.RoundsPlayed);
        Assert.StartsWith("The embeddings endpoint failed (", Assert.Single(broken.Warnings), StringComparison.Ordinal);
        Assert.Equal(1.0, Assert.Single(broken.Checkpoints).Score);
    }

    /// <summary>A log that cancels once a line with <paramref name="marker"/> is written, as Ctrl+C would.</summary>
    private sealed class CancelAfter(string marker, CancellationTokenSource cancel) : OnLine(marker, cancel.Cancel);

    /// <summary>A log that runs <paramref name="then"/> when a line with <paramref name="marker"/> is written.</summary>
    private class OnLine(string marker, Action then) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.Contains(marker, StringComparison.Ordinal) ?? false)
            {
                then();
            }
        }
    }

    private static object? Scalar(string database, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_output, recursive: true);
        }
        catch (IOException)
        {
            // Nothing was written, or best effort: the OS temp folder is cleaned eventually.
        }
    }
}
