using System.Globalization;
using System.Reflection;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// The memory test harness (spec §12, #25, docs/memory-harness.md): every model under test plays every script of the chosen languages, one run
/// after another, each on a fresh server; the report goes into a new folder under <see cref="HarnessOptions.OutputDirectory"/>, next to each run's
/// server data. It is written again after every run, so a harness stopped by Ctrl+C (or anything else) keeps the report of the runs it played;
/// cancelled, it reports the run under way as cancelled and plays no more.
/// </summary>
public static class Harness
{
    /// <summary>Plays every run and writes the report; returns it with the folder it is in.</summary>
    public static async Task<(HarnessReport Report, string Folder)> RunAsync(HarnessOptions options, TextWriter log, CancellationToken ct = default)
    {
        // The server's log lines come from its own threads (HarnessHost).
        log = TextWriter.Synchronized(log);
        var scripts = AdventureScript.LoadAll(options.ScriptsDirectory).Where(s => options.Languages.Contains(s.Language)).ToList();
        if (scripts.Count == 0)
        {
            throw new HarnessException($"No script in {options.ScriptsDirectory} is in {string.Join(", ", options.Languages)}.");
        }
        var started = DateTimeOffset.UtcNow;
        var folder = Path.Join(options.OutputDirectory, started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        log.WriteLine($"Memory harness: {options.Models.Count} model(s), {scripts.Count} script(s); report and data in {folder}");
        var runs = new List<RunReport>();
        var (version, commit) = AppVersion();
        var settings = new ReportSettings(options.BaseUrl, options.ContextSize, options.UtilityContextSize, options.UtilityModel, options.MaxRounds,
            options.EmbeddingModel);
        var report = new HarnessReport(version, commit, started, started, settings, runs);
        foreach (var (model, script) in options.Models.SelectMany(m => scripts.Select(s => (m, s))))
        {
            log.WriteLine($"{model}: {script.Id} ({script.Language}) starts.");
            var data = Path.Join(folder, $"{Slug(model)}-{script.Id}");
            runs.Add(await new AdventureRun(options, model, script, data, log).RunAsync(folder, ct));
            report = report with { FinishedAt = DateTimeOffset.UtcNow, Runs = [.. runs] };
            // Written whatever happens next, without the cancellation: a report of what was played is the point of stopping.
            await ReportWriter.WriteAsync(report, folder, CancellationToken.None);
            if (ct.IsCancellationRequested)
            {
                break;
            }
        }
        log.WriteLine($"Report: {Path.Join(folder, ReportWriter.MarkdownFile)}");
        return (report, folder);
    }

    /// <summary>
    /// The server's version and the commit it was built from, as its assembly's informational version says (<c>0.0.0-dev+&lt;commit&gt;</c>: the SDK
    /// adds the commit when it builds from a git checkout); "unknown" without one.
    /// </summary>
    public static (string Version, string Commit) AppVersion()
    {
        var informational = typeof(StoryNames).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        return informational.Split('+', 2) is [var version, var commit] ? (version, commit) : (informational, "unknown");
    }

    /// <summary>A model id as part of a folder name: its letters and digits, every other run of characters one dash ("ibm/granite-4.1-8b": "ibm-granite-4-1-8b").</summary>
    public static string Slug(string model)
    {
        var slug = string.Concat(model.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }
        return slug.Trim('-') is { Length: > 0 } trimmed ? trimmed[..Math.Min(trimmed.Length, 60)] : "model";
    }
}

/// <summary>
/// The command line (<see cref="HarnessOptions.Usage"/>): exit code 0 when every run played every round, 1 when one stopped or Ctrl+C stopped the
/// harness (the report then has what was played), 2 for bad options or scripts.
/// </summary>
public static class HarnessMain
{
    /// <summary>Runs the harness with the command line's options.</summary>
    public static async Task<int> Main(string[] args)
    {
        if (args is [] or ["--help"] or ["-h"])
        {
            Console.WriteLine(HarnessOptions.Usage);
            return args.Length == 0 ? 2 : 0;
        }
        var (options, error) = HarnessOptions.Parse(args, Environment.GetEnvironmentVariable);
        if (options is null)
        {
            await Console.Error.WriteLineAsync(error);
            await Console.Error.WriteLineAsync("Run with --help for the options.");
            return 2;
        }
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C stops the run under way and writes the report; a second one ends the process at once.
            e.Cancel = !cancel.IsCancellationRequested;
            if (e.Cancel)
            {
                Console.Error.WriteLine("Stopping after the run under way's report; press Ctrl+C again to quit at once.");
                cancel.Cancel();
            }
        };
        try
        {
            var (report, _) = await Harness.RunAsync(options, Console.Out, cancel.Token);
            return !cancel.IsCancellationRequested && report.Runs.All(r => r.Error is null) ? 0 : 1;
        }
        catch (HarnessException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 2;
        }
    }
}
