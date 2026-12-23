using System.Text.RegularExpressions;

namespace GhostQuillDM.Llm;

/// <summary>
/// What an LLM call is for, as the call log records it (ADR-0020): its <see cref="Purpose"/> (<see cref="LlmPurposes"/>), the adventure
/// it belongs to (none for an admin's provider test), and for a DM turn the round and attempt. <see cref="Retry"/> marks a call that
/// repeats an earlier one: the automatic retry after a transient failure, the campaign bible's second call with a larger token cap (#87), or the
/// JSON chat's retry with the validation error.
/// </summary>
public sealed record LlmCallInfo(string Purpose, long? AdventureId = null, int? Round = null, int? Attempt = null, bool Retry = false);

/// <summary>The purposes of LLM calls (<see cref="LlmCallInfo.Purpose"/>), as stored in the call log and shown to admins.</summary>
public static class LlmPurposes
{
    /// <summary>A round's DM turn (the first generation, the host's Retry, or the automatic retry of either).</summary>
    public const string DmTurn = "dm_turn";

    /// <summary>The host regenerating the latest DM turn (round 0 included).</summary>
    public const string Regeneration = "regeneration";

    /// <summary>The opening narration (round 0) written when the adventure starts.</summary>
    public const string Opening = "opening";

    /// <summary>The campaign bible written when the adventure starts.</summary>
    public const string Bible = "bible";

    /// <summary>Condensing a long action (#23).</summary>
    public const string Condense = "condense";

    /// <summary>Rewriting the broken mechanical tags of a DM turn on the utility model (#13, ADR-0019).</summary>
    public const string TagExtraction = "tag_extraction";

    /// <summary>The Archivist turning a final round into memories and thread changes (#17, ADR-0021): a JSON chat on the utility model.</summary>
    public const string Archivist = "archivist";

    /// <summary>Closing a chapter: its summary from its rounds' summaries (#21, ADR-0027), a JSON chat on the utility model.</summary>
    public const string ChapterSummary = "chapter_summary";

    /// <summary>Refreshing the synopsis from the chapter summaries after a chapter closed (#21, ADR-0027), a JSON chat on the utility model.</summary>
    public const string Synopsis = "synopsis";

    /// <summary>An admin's provider test (streamed, or the structured-output test).</summary>
    public const string ProviderTest = "provider_test";

    /// <summary>
    /// A call to the provider's embeddings endpoint (#24, ADR-0029): memories embedded in the background after they are archived (or backfilled),
    /// a DM turn's retrieval embedding its query, or the admin's embeddings test.
    /// </summary>
    public const string Embedding = "embedding";

    /// <summary>
    /// The memory test harness's probe (#25, docs/memory-harness.md): a question asked in the prompt of the next DM turn, never a turn itself. It
    /// neither calibrates nor resets the calibration (<see cref="TokenCalibrationStore"/>).
    /// </summary>
    public const string MemoryProbe = "memory_probe";
}

/// <summary>How a model name in a response is compared with the one requested.</summary>
public static partial class LlmModels
{
    /// <summary>
    /// Whether <paramref name="answered"/> names the model that was <paramref name="requested"/>. Both names are compared without a
    /// publisher prefix (<c>ibm/granite</c> and <c>granite</c> are the same) and in any case. Beyond that, the answer may only add what
    /// names the same model: Ollama's <c>:latest</c> tag, a date that marks a snapshot (<c>gpt-4o-2024-08-06</c>,
    /// <c>claude-x-20250101</c>, <c>gpt-4-0613</c>), or a quantisation (<c>@q4_k_m</c>, <c>-q4_k_m</c>, <c>:8b-q4_K_M</c>, <c>@4bit</c>,
    /// <c>-f16</c>). Anything else is a substitution, also a bigger sibling (<c>llama3-70b</c> for
    /// <c>llama3</c>): LM Studio answers an unknown model id with the only model it has loaded, and the response's <c>model</c> is the only
    /// sign of it.
    /// </summary>
    public static bool Same(string requested, string answered)
    {
        var wanted = Bare(requested);
        var got = Bare(answered);
        if (string.Equals(wanted, got, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!got.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var rest = got[wanted.Length..];
        return string.Equals(rest, ":latest", StringComparison.OrdinalIgnoreCase) || SnapshotSuffix().IsMatch(rest) || QuantisationSuffix().IsMatch(rest);
    }

    /// <summary>The name without a publisher or path prefix (everything up to the last <c>/</c>).</summary>
    private static string Bare(string model) => model[(model.LastIndexOf('/') + 1)..];

    /// <summary>A snapshot date after the name: <c>-YYYY-MM-DD</c>, <c>-YYYYMMDD</c> or <c>-MMDD</c>.</summary>
    [GeneratedRegex(@"^-(\d{4}-\d{2}-\d{2}|\d{8}|\d{4})$")]
    private static partial Regex SnapshotSuffix();

    /// <summary>
    /// A quantisation after the name, behind <c>@</c>, <c>:</c> or <c>-</c>, optionally after the size it belongs to (<c>:8b-q4_K_M</c>):
    /// llama.cpp's <c>q4_k_m</c>/<c>iq3_xs</c>, float and integer widths, MLX's <c>4bit</c>, and the usual formats.
    /// </summary>
    [GeneratedRegex(@"^[@:-](\d+(\.\d+)?b-)?(i?q\d+(_[a-z0-9]+)*|b?f(p)?(16|32)|fp8|int[48]|\d+bit|awq|gptq|gguf|mlx)$", RegexOptions.IgnoreCase)]
    private static partial Regex QuantisationSuffix();
}
