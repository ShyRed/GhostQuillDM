using System.Globalization;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// How the harness runs (docs/memory-harness.md): the OpenAI-compatible provider (base URL with its version path, the models under test, the utility
/// model, the context sizes, the API key), which scripts it plays, and where the report goes (outside the repository by default).
/// </summary>
public sealed record HarnessOptions
{
    /// <summary>LM Studio's default address (docs/research/local-llm-servers.md).</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:1234/v1";

    /// <summary>The environment variable the API key may come from, so it stays out of the shell history.</summary>
    public const string ApiKeyVariable = "GHOSTQUILL_HARNESS_API_KEY";

    public string BaseUrl { get; init; } = DefaultBaseUrl;

    /// <summary>The narration models under test; each plays every script.</summary>
    public IReadOnlyList<string> Models { get; init; } = [];

    /// <summary>The utility model (Archivist, chapters); null: each model is its own utility model.</summary>
    public string? UtilityModel { get; init; }

    public int ContextSize { get; init; } = 16384;

    public int? UtilityContextSize { get; init; }

    public string? ApiKey { get; init; }

    /// <summary>The adventure languages whose scripts are played.</summary>
    public IReadOnlyList<string> Languages { get; init; } = AdventureScript.Languages;

    public string ScriptsDirectory { get; init; } = Path.Join(AppContext.BaseDirectory, "Scripts");

    /// <summary>Where each run's folder (report and server data) is made.</summary>
    public string OutputDirectory { get; init; } = Path.Join(Path.GetTempPath(), "ghostquill-memory-harness");

    /// <summary>At most this many rounds of each script (a short run); probes after them are not asked.</summary>
    public int? MaxRounds { get; init; }

    /// <summary>The longest a DM turn (with its wait for the Archivist), the opening or a probe may take.</summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>The longest the background memory work (Archivist, chapters) may take to settle before probes are asked.</summary>
    public TimeSpan SettleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    public const string Usage = """
        GhostQuillDM memory harness: plays scripted adventures against an OpenAI-compatible provider and scores the DM's memory.

        Usage: dotnet run --project tools/GhostQuillDM.MemoryHarness -- --model <id> [options]

          --model <id>                 A narration model under test; repeat it or separate ids by commas to compare models.
          --base-url <url>             The provider's base URL with its version path (default http://127.0.0.1:1234/v1, LM Studio).
          --utility-model <id>         The utility model (Archivist, chapters); default: the model under test.
          --context-size <tokens>      The narration model's context (default 16384).
          --utility-context-size <n>   The utility model's context (default: the narration model's).
          --api-key <key>              The provider's API key; better: the GHOSTQUILL_HARNESS_API_KEY environment variable.
          --languages <de,en>          The adventure languages to play (default de,en).
          --scripts <folder>           The scripts folder (default: Scripts next to the executable).
          --out <folder>               Where the run's folder is made (default: ghostquill-memory-harness in the temp folder).
          --rounds <n>                 Play at most n rounds of each script (probes after them are skipped).
          --turn-timeout <minutes>     The longest one DM turn, opening or probe may take (default 20).
          --settle-timeout <minutes>   The longest the memory work may take to settle before probes (default 30).
        """;

    /// <summary>The options from the command line, or why they are not valid. The API key falls back to <see cref="ApiKeyVariable"/>.</summary>
    public static (HarnessOptions? Options, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var options = new HarnessOptions { ApiKey = environment(ApiKeyVariable) is { Length: > 0 } key ? key : null };
        var models = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Count)
            {
                return (null, $"{name} needs a value, or is unknown.");
            }
            var value = args[++i];
            switch (name)
            {
                case "--model":
                    models.AddRange(List(value));
                    break;
                case "--base-url":
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    {
                        return (null, "--base-url must be an http or https URL.");
                    }
                    options = options with { BaseUrl = value.TrimEnd('/') };
                    break;
                case "--utility-model":
                    options = options with { UtilityModel = value };
                    break;
                case "--context-size" when Positive(value) is { } size:
                    options = options with { ContextSize = size };
                    break;
                case "--utility-context-size" when Positive(value) is { } size:
                    options = options with { UtilityContextSize = size };
                    break;
                case "--api-key":
                    options = options with { ApiKey = value };
                    break;
                case "--languages":
                    var languages = List(value);
                    if (languages.Count == 0 || languages.Any(l => !AdventureScript.Languages.Contains(l)))
                    {
                        return (null, "--languages takes de, en or both.");
                    }
                    options = options with { Languages = languages };
                    break;
                case "--scripts":
                    options = options with { ScriptsDirectory = Path.GetFullPath(value) };
                    break;
                case "--out":
                    options = options with { OutputDirectory = Path.GetFullPath(value) };
                    break;
                case "--rounds" when Positive(value) is { } rounds:
                    options = options with { MaxRounds = rounds };
                    break;
                case "--turn-timeout" when Positive(value) is { } minutes:
                    options = options with { TurnTimeout = TimeSpan.FromMinutes(minutes) };
                    break;
                case "--settle-timeout" when Positive(value) is { } minutes:
                    options = options with { SettleTimeout = TimeSpan.FromMinutes(minutes) };
                    break;
                default:
                    return (null, $"{name} {value} is not a valid option.");
            }
        }
        return models.Count == 0 ? (null, "Name at least one --model.") : (options with { Models = models }, null);
    }

    private static List<string> List(string value) =>
        [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static int? Positive(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;
}
