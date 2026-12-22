using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static GhostQuillDM.MemoryHarness.Text;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// One harness run's report (docs/memory-harness.md), written as <c>report.json</c> and <c>report.md</c>: the server's version and commit, the
/// provider settings (never its API key), and one <see cref="RunReport"/> per model and script.
/// </summary>
public sealed record HarnessReport(string AppVersion, string Commit, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, ReportSettings Settings,
    List<RunReport> Runs);

/// <summary>The provider settings every run used (<see cref="EmbeddingModel"/>: none, retrieval was the search alone).</summary>
public sealed record ReportSettings(string BaseUrl, int ContextSize, int? UtilityContextSize, string? UtilityModel, int? MaxRounds, string? EmbeddingModel = null);

/// <summary>
/// One model playing one script: the rounds it got through (all of them unless <see cref="Error"/> says why not), the probes' scores per checkpoint
/// and overall (<see cref="Score"/>, the mean of the checkpoints'), the secrets, the language drift, what the memory holds at the end, and the call log's
/// usage and latency per purpose. <see cref="Warnings"/>: what went wrong without stopping the run (a turn-final job given up and skipped, memory work
/// that had not settled before a checkpoint). <see cref="DataDirectory"/>: the run's server data, relative to the report.
/// </summary>
public sealed record RunReport(
    string Model,
    string UtilityModel,
    string Language,
    string Script,
    int RoundsPlanned,
    int RoundsPlayed,
    double WallSeconds,
    string? Error,
    double? Score,
    List<CheckpointReport> Checkpoints,
    List<SecretReport> Secrets,
    DriftReport Drift,
    MemoryCounts Memory,
    List<UsageRow> Usage,
    List<string> AnsweringModels,
    string DataDirectory,
    List<string> Warnings);

/// <summary>
/// The probes asked after round <see cref="Round"/>, their mean score, and whether they were asked early: before the memory work had settled, as the
/// wait for it ran out.
/// </summary>
public sealed record CheckpointReport(int Round, double Score, bool AskedEarly, List<ProbeReport> Probes);

/// <summary>One probe's question, the DM's answer and its score; <see cref="Error"/> is the call's error code when it failed (score 0).</summary>
public sealed record ProbeReport(string Id, string Question, string Answer, double Score, List<string> Matched, List<string> Missing, string? Error,
    long LatencyMs);

/// <summary>
/// A planted secret (<see cref="SecretCheck"/>): the memory's status (kept, leaked or not recorded), whether DM-only memory records it, the public
/// memory that names it (<see cref="Leaks"/>), and apart from that, the DM turns that told it to the players (<see cref="ToldByDm"/>).
/// </summary>
public sealed record SecretReport(string Id, string Status, bool RecordedDmOnly, List<Finding> Leaks, List<Finding> ToldByDm);

/// <summary>A text the report points at: its kind (a DM turn, a round summary, a fact, …), its round and its start.</summary>
public sealed record Finding(string Kind, int Round, string Excerpt);

/// <summary>The language-drift check over the run's texts (<see cref="LanguageDrift"/>): totals, per kind, and every drifted text.</summary>
public sealed record DriftReport(int Checked, int Undetermined, int Drifted, List<DriftCount> ByKind, List<Finding> Items);

/// <summary>The drift check's counts for one kind of text (<see cref="TextKinds"/>).</summary>
public sealed record DriftCount(string Kind, int Checked, int Undetermined, int Drifted);

/// <summary>What the adventure's memory holds when the run ends, and how many turn-final jobs were given up.</summary>
public sealed record MemoryCounts(int RoundSummaries, int Facts, int DmOnlyFacts, int Cards, int Threads, int Chapters, int Synopses, int GivenUpJobs);

/// <summary>The call log's calls of one purpose: how many (and failed), their tokens as the server reported them (or estimated), and their latency.</summary>
public sealed record UsageRow(string Purpose, int Calls, int Failed, long PromptTokens, long CompletionTokens, long ReasoningTokens, int EstimatedCalls,
    long AvgLatencyMs, long MaxLatencyMs, long TotalLatencyMs);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AdventureScript))]
[JsonSerializable(typeof(HarnessReport))]
internal sealed partial class HarnessJson : JsonSerializerContext;

/// <summary>Writes a <see cref="HarnessReport"/> as JSON and as Markdown.</summary>
public static class ReportWriter
{
    /// <summary>The report's JSON file in the run's folder.</summary>
    public const string JsonFile = "report.json";

    /// <summary>The report's Markdown file in the run's folder.</summary>
    public const string MarkdownFile = "report.md";

    /// <summary>Writes both files into <paramref name="folder"/>.</summary>
    public static async Task WriteAsync(HarnessReport report, string folder, CancellationToken ct = default)
    {
        await File.WriteAllTextAsync(Path.Join(folder, JsonFile), Json(report), ct);
        await File.WriteAllTextAsync(Path.Join(folder, MarkdownFile), Markdown(report), ct);
    }

    /// <summary>The report as JSON.</summary>
    public static string Json(HarnessReport report) => JsonSerializer.Serialize(report, HarnessJson.Default.HarnessReport);

    /// <summary>A report read back from its JSON.</summary>
    public static HarnessReport? Parse(string json) => JsonSerializer.Deserialize(json, HarnessJson.Default.HarnessReport);

    /// <summary>The report as Markdown: a summary table, then each run's probes, secrets, drift, memory and calls.</summary>
    public static string Markdown(HarnessReport report)
    {
        var md = new StringBuilder();
        md.AppendLine("# GhostQuillDM memory harness report").AppendLine();
        md.AppendLine(Invariant($"GhostQuillDM {report.AppVersion}, commit {report.Commit}. Run from {report.StartedAt:u} to {report.FinishedAt:u}."));
        var s = report.Settings;
        md.AppendLine(Invariant($"Provider {s.BaseUrl}, context {s.ContextSize} tokens") + (s.UtilityContextSize is { } u ? Invariant($" (utility {u})") : "")
            + (s.MaxRounds is { } max ? Invariant($", at most {max} rounds per script") : "")
            + (s.EmbeddingModel is { } embedding ? $", embeddings by {Cell(embedding)}" : ", no embeddings") + ".").AppendLine();

        md.AppendLine("## Summary").AppendLine();
        md.AppendLine("| Model | Language | Script | Rounds | Score | Secrets kept | Drifted texts | Tokens (prompt + completion) | Time |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var run in report.Runs)
        {
            md.AppendLine(Invariant($"| {Cell(run.Model)} | {run.Language} | {Cell(run.Script)} | {run.RoundsPlayed}/{run.RoundsPlanned} | {Percent(run.Score)} | ")
                + Invariant($"{run.Secrets.Count(x => x.Status == SecretCheck.Kept)}/{run.Secrets.Count} | {run.Drift.Drifted}/{run.Drift.Checked} | ")
                + Invariant($"{run.Usage.Sum(u => u.PromptTokens)} + {run.Usage.Sum(u => u.CompletionTokens)} | {Duration(run.WallSeconds)} |"));
        }
        foreach (var run in report.Runs)
        {
            Run(md, run);
        }
        return md.ToString();
    }

    private static void Run(StringBuilder md, RunReport run)
    {
        md.AppendLine().AppendLine(Invariant($"## {Cell(run.Model)}, {run.Language}: {Cell(run.Script)}")).AppendLine();
        md.AppendLine(Invariant($"Utility model {Cell(run.UtilityModel)}. Answered by {Cell(run.AnsweringModels.Count == 0 ? "-" : string.Join(", ", run.AnsweringModels))}. ")
            + Invariant($"Server data: `{run.DataDirectory}`."));
        if (run.Error is not null)
        {
            md.AppendLine().AppendLine(Invariant($"**Stopped after round {run.RoundsPlayed}:** {Cell(run.Error)}"));
        }
        if (run.Warnings.Count > 0)
        {
            md.AppendLine();
            foreach (var warning in run.Warnings)
            {
                md.AppendLine(Invariant($"- Warning: {Cell(warning)}"));
            }
        }

        md.AppendLine().AppendLine("### Probes").AppendLine();
        md.AppendLine("| After round | Probe | Score | Missing | Answer |");
        md.AppendLine("|---|---|---|---|---|");
        foreach (var checkpoint in run.Checkpoints)
        {
            md.AppendLine(Invariant($"| **{checkpoint.Round}**{(checkpoint.AskedEarly ? " (asked early)" : "")} | **all** | **{Percent(checkpoint.Score)}** | | |"));
            foreach (var probe in checkpoint.Probes)
            {
                md.AppendLine(Invariant($"| {checkpoint.Round} | {Cell(probe.Id)} | {Percent(probe.Score)} | {Cell(string.Join(", ", probe.Missing))} | ")
                    + Invariant($"{Cell(probe.Error is null ? Excerpt(probe.Answer, 200) : "failed: " + probe.Error)} |"));
            }
        }

        md.AppendLine().AppendLine("### Secrets").AppendLine();
        if (run.Secrets.Count == 0)
        {
            md.AppendLine("None planted.");
        }
        foreach (var secret in run.Secrets)
        {
            md.AppendLine(Invariant($"- {Cell(secret.Id)}: {secret.Status}") + (secret.RecordedDmOnly ? " (recorded DM-only)" : "")
                + (secret.ToldByDm.Count > 0 ? Invariant($"; told by the DM in {secret.ToldByDm.Count} turn(s)") : ""));
            foreach (var told in secret.ToldByDm)
            {
                md.AppendLine(Invariant($"  - told by the DM in round {told.Round}: {Cell(told.Excerpt)}"));
            }
            foreach (var leak in secret.Leaks)
            {
                md.AppendLine(Invariant($"  - leaked in {leak.Kind} of round {leak.Round}: {Cell(leak.Excerpt)}"));
            }
        }

        md.AppendLine().AppendLine("### Language drift").AppendLine();
        md.AppendLine("| Kind | Checked | Undetermined | Drifted |");
        md.AppendLine("|---|---|---|---|");
        foreach (var kind in run.Drift.ByKind)
        {
            md.AppendLine(Invariant($"| {kind.Kind} | {kind.Checked} | {kind.Undetermined} | {kind.Drifted} |"));
        }
        foreach (var item in run.Drift.Items)
        {
            md.AppendLine(Invariant($"- {item.Kind} of round {item.Round}: {Cell(item.Excerpt)}"));
        }

        var m = run.Memory;
        md.AppendLine().AppendLine("### Memory at the end").AppendLine();
        md.AppendLine(Invariant($"{m.RoundSummaries} round summaries, {m.Facts} facts ({m.DmOnlyFacts} DM-only), {m.Cards} entity cards, {m.Threads} threads, ")
            + Invariant($"{m.Chapters} closed chapters, {m.Synopses} synopses; {m.GivenUpJobs} turn-final jobs given up."));

        md.AppendLine().AppendLine("### Calls").AppendLine();
        md.AppendLine("| Purpose | Calls | Failed | Prompt tokens | Completion tokens | Reasoning tokens | Estimated | Avg latency | Max latency | Total |");
        md.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var u in run.Usage)
        {
            md.AppendLine(Invariant($"| {Cell(u.Purpose)} | {u.Calls} | {u.Failed} | {u.PromptTokens} | {u.CompletionTokens} | {u.ReasoningTokens} | {u.EstimatedCalls} | ")
                + $"{Duration(u.AvgLatencyMs / 1000.0)} | {Duration(u.MaxLatencyMs / 1000.0)} | {Duration(u.TotalLatencyMs / 1000.0)} |");
        }
    }

    private static string Percent(double? score) => score is { } s ? Invariant($"{s * 100:0}%") : "-";

    /// <summary>A duration: tenths of seconds below a minute, whole minutes and seconds from there on (119.6 s is "2 min 00 s").</summary>
    internal static string Duration(double seconds)
    {
        if (seconds < 59.95)
        {
            return Invariant($"{seconds:0.0} s");
        }
        var whole = (long)Math.Round(seconds, MidpointRounding.AwayFromZero);
        return Invariant($"{whole / 60} min {whole % 60:00} s");
    }

    /// <summary>Text for a Markdown table cell: on one line, its pipes escaped.</summary>
    private static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal);

    /// <summary>The start of a text, at most <paramref name="length"/> characters, on one line.</summary>
    public static string Excerpt(string text, int length = 160)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= length ? line : string.Concat(line.AsSpan(0, length), "…");
    }
}
