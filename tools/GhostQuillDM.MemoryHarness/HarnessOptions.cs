using System.Globalization;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// How the harness runs (docs/memory-harness.md): the OpenAI-compatible provider (base URL with its version path, the models under test, the utility
/// model, the context sizes, the API key, an optional embeddings endpoint), which scripts it plays, and where the report goes (outside the repository
/// by default).
/// </summary>
public sealed record HarnessOptions
{
    /// <summary>LM Studio's default address (docs/research/local-llm-servers.md).</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:1234/v1";

    /// <summary>The environment variable the API key may come from, so it stays out of the shell history.</summary>
    public const string ApiKeyVariable = "GHOSTQUILL_HARNESS_API_KEY";

    /// <summary>The environment variable the embeddings endpoint's API key may come from.</summary>
    public const string EmbeddingApiKeyVariable = "GHOSTQUILL_HARNESS_EMBEDDING_API_KEY";

    /// <summary>The provider's base URL, with its version path.</summary>
    public string BaseUrl { get; init; } = DefaultBaseUrl;

    /// <summary>The narration models under test; each plays every script.</summary>
    public IReadOnlyList<string> Models { get; init; } = [];

    /// <summary>The utility model (Archivist, chapters); null: each model is its own utility model.</summary>
    public string? UtilityModel { get; init; }

    /// <summary>The narration model's context, in tokens.</summary>
    public int ContextSize { get; init; } = 16384;

    /// <summary>The utility model's context; null: the narration model's.</summary>
    public int? UtilityContextSize { get; init; }

    /// <summary>The provider's API key, if it needs one. Never written to the report, and cleared from the run's data when it ends (<see cref="KeyScrub"/>).</summary>
    public string? ApiKey { get; init; }

    /// <summary>The embeddings model (#24, ADR-0029); null: the provider has no embeddings endpoint, and retrieval is the search alone.</summary>
    public string? EmbeddingModel { get; init; }

    /// <summary>The embeddings' dimension, which the server needs with a model.</summary>
    public int? EmbeddingDimension { get; init; }

    /// <summary>The embeddings' prefix scheme (<c>none</c> or <c>nomic</c>).</summary>
    public string? EmbeddingPrefix { get; init; }

    /// <summary>The embeddings endpoint's own base URL; null: the provider's.</summary>
    public string? EmbeddingBaseUrl { get; init; }

    /// <summary>The embeddings endpoint's own API key.</summary>
    public string? EmbeddingApiKey { get; init; }

    /// <summary>The adventure languages whose scripts are played.</summary>
    public IReadOnlyList<string> Languages { get; init; } = AdventureScript.Languages;

    /// <summary>Where the scripts are (every <c>*.json</c> file in it).</summary>
    public string ScriptsDirectory { get; init; } = Path.Join(AppContext.BaseDirectory, "Scripts");

    /// <summary>Where each run's folder (report and server data) is made.</summary>
    public string OutputDirectory { get; init; } = Path.Join(Path.GetTempPath(), "ghostquill-memory-harness");

    /// <summary>At most this many rounds of each script (a short run); probes after them are not asked.</summary>
    public int? MaxRounds { get; init; }

    /// <summary>
    /// The longest a DM turn waits for an Archivist pass still under way (the server's <c>GhostQuill:ArchivistWaitTimeout</c> in the run). The
    /// harness waits for a turn this long plus the server's own bounds on its calls (<see cref="AdventureRun"/>).
    /// </summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// The longest the background memory work (Archivist, chapters) may take to settle before probes are asked; null: as long as a job takes
    /// whose every try runs to the call cap, from the server's retry schedule (<see cref="AdventureRun.Waits"/>).
    /// </summary>
    public TimeSpan? SettleTimeout { get; init; }

    /// <summary>
    /// How long the later waits of a run for the memory work last once one has run out; null: about one try (no option: the tests shorten it, to tell
    /// it from the first).
    /// </summary>
    internal TimeSpan? SettleAgainTimeout { get; init; }

    /// <summary>
    /// How long a failed turn-final job waits before its first retry, each further one twice as long, up to the server's 8 tries (no option: the
    /// tests shorten it, so a given-up round takes seconds, not minutes).
    /// </summary>
    internal TimeSpan FinalRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The command line's help.</summary>
    public const string Usage = """
        GhostQuillDM memory harness: plays scripted adventures against an OpenAI-compatible provider and scores the DM's memory.

        Usage: dotnet run --project tools/GhostQuillDM.MemoryHarness -- --model <id> [options]

          --model <id>                 A narration model under test; repeat it or separate ids by commas to compare models.
          --base-url <url>             The provider's base URL with its version path (default http://127.0.0.1:1234/v1, LM Studio).
          --utility-model <id>         The utility model (Archivist, chapters); default: the model under test.
          --context-size <tokens>      The narration model's context (default 16384).
          --utility-context-size <n>   The utility model's context (default: the narration model's).
          --api-key <key>              The provider's API key; better: the GHOSTQUILL_HARNESS_API_KEY environment variable.
          --embedding-model <id>       An embeddings model, so retrieval also scores by vectors (default: none, the search alone).
          --embedding-dimension <n>    Its vectors' dimension (needed with a model).
          --embedding-prefix <scheme>  none (default) or nomic.
          --embedding-base-url <url>   The embeddings endpoint's base URL (default: the provider's).
          --embedding-api-key <key>    Its API key; better: GHOSTQUILL_HARNESS_EMBEDDING_API_KEY.
          --languages <de,en>          The adventure languages to play (default de,en).
          --scripts <folder>           The scripts folder (default: Scripts next to the executable).
          --out <folder>               Where the run's folder is made (default: ghostquill-memory-harness in the temp folder).
          --rounds <n>                 Play at most n rounds of each script (probes after them are skipped).
          --turn-timeout <minutes>     How long a DM turn may wait for the Archivist (default 20); the harness waits for the turn
                                       that long plus the server's own call bounds.
          --settle-timeout <minutes>   The longest the memory work may take to settle before probes (default: about 85, as long as
                                       a job takes whose 8 tries all time out); it ends as soon as the work is done, and once
                                       it has run out, later waits of the run are short.
        """;

    /// <summary>The options from the command line, or why they are not valid. The API key falls back to <see cref="ApiKeyVariable"/>.</summary>
    public static (HarnessOptions? Options, string? Error) Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        var options = new HarnessOptions
        {
            ApiKey = environment(ApiKeyVariable) is { Length: > 0 } key ? key : null,
            EmbeddingApiKey = environment(EmbeddingApiKeyVariable) is { Length: > 0 } embeddingKey ? embeddingKey : null,
        };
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
                case "--embedding-model":
                    options = options with { EmbeddingModel = value };
                    break;
                case "--embedding-dimension" when Positive(value) is { } dimension:
                    options = options with { EmbeddingDimension = dimension };
                    break;
                case "--embedding-prefix" when value is "none" or "nomic":
                    options = options with { EmbeddingPrefix = value };
                    break;
                case "--embedding-base-url":
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var embeddingUri) || embeddingUri.Scheme is not ("http" or "https"))
                    {
                        return (null, "--embedding-base-url must be an http or https URL.");
                    }
                    options = options with { EmbeddingBaseUrl = value.TrimEnd('/') };
                    break;
                case "--embedding-api-key":
                    options = options with { EmbeddingApiKey = value };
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
        if (options.EmbeddingModel is not null && options.EmbeddingDimension is null)
        {
            return (null, "--embedding-model needs --embedding-dimension.");
        }
        return models.Count == 0 ? (null, "Name at least one --model.") : (options with { Models = models }, null);
    }

    private static List<string> List(string value) =>
        [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static int? Positive(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;
}
