using GhostQuillDM.Adventures;
using GhostQuillDM.Data;

namespace GhostQuillDM.Llm;

/// <summary>
/// A provider model's calibration in one adventure language (ADR-0025), as admins see it: the measured characters per token of its prompts
/// (null before any was measured) and of its replies (reasoning left out), each with the number of calls it was measured from, and how often the
/// server refused a prompt as too long for its context.
/// </summary>
public sealed record CalibrationView(string Model, string Language, double? PromptCharsPerToken, int PromptSamples, double? OutputCharsPerToken,
    int OutputSamples, int Overflows, DateTimeOffset UpdatedAt);

/// <summary>
/// How text is counted in tokens before a call (spec §6, ADR-0025, docs/research/local-llm-servers.md §5): characters (Unicode code points)
/// per token, a cautious seed per adventure language until a provider's model is calibrated from the usage its server reports.
/// </summary>
public static class TokenEstimates
{
    /// <summary>
    /// What one chat message costs beyond its text in the model's chat template, in tokens (measured: 8 on Granite, 16 on Gemma). The smaller
    /// value: a template that costs more makes the calibrated ratio a little lower, so the estimate errs on the cautious side.
    /// </summary>
    public const int MessageOverheadTokens = 8;

    /// <summary>The share a calibrated ratio (and, after repeated context overflows, the seed) is lowered by before it sizes a prompt.</summary>
    public const double SafetyMargin = 0.1;

    /// <summary>
    /// The bounds of a sample, and of the estimate, as multiples of the language's seed: down to 0.6, up to 1.3 (research §5: the measured
    /// models packed up to 1.3 times the seed in prose; Gemma 10–15% more than Granite). The upper bound is tight on purpose: a server that reports
    /// a fraction of the tokens (only those it did not cache, or after silently cutting the prompt to a smaller loaded context) would otherwise
    /// inflate every budget, and a budget too large fails calls while one too small only shortens the prompt. A sample outside them is not a
    /// measurement and is ignored.
    /// </summary>
    public const double LowestFactor = 0.6;

    public const double HighestFactor = 1.3;

    /// <summary>
    /// The weight of a new sample once the running mean has settled: the first samples are averaged (weight 1/n), later ones smoothed with this
    /// weight, so the estimate follows a model's real ratio quickly and one odd prompt moves it little.
    /// </summary>
    public const double Smoothing = 0.2;

    /// <summary>The seed before any calibration: the lowest ratio measured per language, less a little (research §5).</summary>
    public static double Seed(string language) => language == "de" ? 2.7 : 3.2;

    /// <summary>The lowest and highest ratio a sample or the estimate may have in <paramref name="language"/>.</summary>
    public static (double Lowest, double Highest) Bounds(string language) => (Seed(language) * LowestFactor, Seed(language) * HighestFactor);

    /// <summary>
    /// The characters per token a prompt is sized by: the seed while no prompt was measured, else the calibrated ratio less
    /// <see cref="SafetyMargin"/>; less the margin once more after the server refused prompts as too long more than once
    /// (<paramref name="overflows"/>). Rounded down to a twentieth, so the small moves of a settled estimate rarely change a budget.
    /// </summary>
    public static double Effective(string language, double? calibrated, int overflows = 0)
    {
        var (lowest, highest) = Bounds(language);
        var ratio = calibrated is { } measured ? Math.Clamp(measured, lowest, highest) * (1 - SafetyMargin) : Seed(language);
        return Math.Floor(ratio * (overflows > 1 ? 1 - SafetyMargin : 1) * 20) / 20;
    }

    /// <summary>The estimate after <paramref name="sample"/>, given the estimate so far and how many samples it was made from.</summary>
    internal static double Smoothed(string language, double? current, int samples, double sample)
    {
        var (lowest, highest) = Bounds(language);
        if (current is not { } before || samples <= 0)
        {
            return Math.Clamp(sample, lowest, highest);
        }
        var weight = Math.Max(Smoothing, 1.0 / (samples + 1));
        return Math.Clamp(before + (weight * (sample - before)), lowest, highest);
    }

    /// <summary>A text's length in Unicode code points, the unit of every prompt budget.</summary>
    public static int CodePoints(string text) => text.EnumerateRunes().Count();
}

/// <summary>
/// The token calibration in the database (migration 0018, ADR-0025): per provider, model and adventure language, the smoothed characters per
/// token of prompts and replies. The call log's writer feeds it each finished call (<see cref="ObserveAsync"/>); the DM's prompt, condensing, the
/// tag extraction and the Archivist read it (<see cref="CharsPerTokenAsync"/>).
/// </summary>
public sealed class TokenCalibrationStore(Db db, TimeProvider clock)
{
    /// <summary>The calls that calibrate: the DM's (on the narration model) and the Archivist's, its chapter summaries and synopses included (on the utility model), in an adventure language.</summary>
    private static readonly HashSet<string> Calibrating =
        [LlmPurposes.DmTurn, LlmPurposes.Regeneration, LlmPurposes.Opening, LlmPurposes.Bible, LlmPurposes.Archivist, LlmPurposes.ChapterSummary, LlmPurposes.Synopsis];

    /// <summary>
    /// The purposes whose prompts the server sizes by the estimate: those that calibrate, and condensing and the tag extraction. Only their overflow
    /// says the estimate was too high; another call's leaves the calibration alone: the memory test harness's probe (#25), and an embedding, whose
    /// overflow would reset the embeddings model's key, which nothing reads (the embedder sizes its inputs by the utility model's estimate).
    /// </summary>
    private static readonly HashSet<string> Sized = [.. Calibrating, LlmPurposes.Condense, LlmPurposes.TagExtraction];

    /// <summary>The characters per token to size a prompt in <paramref name="language"/> for <paramref name="model"/> of the provider by.</summary>
    public async Task<double> CharsPerTokenAsync(long providerId, string model, string language, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            "SELECT prompt_ratio, prompt_samples, overflows FROM token_calibrations WHERE provider_id = $provider AND model = $model AND language = $language")
            .With("$provider", providerId).With("$model", model).With("$language", language);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? TokenEstimates.Effective(language, reader.GetInt32(1) > 0 ? reader.GetDouble(0) : null, reader.GetInt32(2))
            : TokenEstimates.Seed(language);
    }

    /// <summary>The provider's calibrations, by model and language.</summary>
    public async Task<List<CalibrationView>> ListAsync(long providerId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT model, language, prompt_ratio, prompt_samples, output_ratio, output_samples, overflows, updated_at FROM token_calibrations
            WHERE provider_id = $provider ORDER BY model, language
            """).With("$provider", providerId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var list = new List<CalibrationView>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new CalibrationView(reader.GetString(0), reader.GetString(1), reader.GetInt32(3) > 0 ? reader.GetDouble(2) : null, reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetDouble(4), reader.GetInt32(5), reader.GetInt32(6), AdventureStore.ParseTime(reader.GetString(7))));
        }
        return list;
    }

    /// <summary>
    /// Calibrates from one finished call of an adventure. A successful DM or Archivist call whose server reported its usage adds a sample: the
    /// prompt's code points over its prompt tokens less <see cref="TokenEstimates.MessageOverheadTokens"/> per message, and the reply's code points
    /// over its completion tokens less the reasoning tokens (a reasoning model's thinking is not reply text); samples outside
    /// <see cref="TokenEstimates.Bounds"/> are ignored. A call the server refused as too long for its context (<c>context_overflow</c>, or an HTTP
    /// 400 that says so), or one whose reported prompt and reply tokens together reach the model's context (the prompt barely fitted, or the
    /// server cut it silently), resets the key's prompt estimate to the seed and counts the overflow, when the server sized that call's prompt by the
    /// estimate (<see cref="Sized"/>). Returns whether anything was stored.
    /// </summary>
    public async Task<bool> ObserveAsync(CallRecord record, CancellationToken ct = default)
    {
        if (record.Call.AdventureId is not { } adventureId)
        {
            return false;
        }
        var overflow = Sized.Contains(record.Call.Purpose) && (IsOverflow(record) || await FillsContextAsync(record, ct));
        if (!overflow && (record.Outcome != CallOutcomes.Ok || record.UsageEstimated || !Calibrating.Contains(record.Call.Purpose)
            || record.PromptTokens is null))
        {
            return false;
        }
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        string? language;
        await using (var find = connection.Command("SELECT language FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        {
            language = await find.ExecuteScalarAsync(ct) as string;
        }
        if (language is null)
        {
            return false;
        }
        var promptSample = overflow ? null : Sample(language, record.Messages.Sum(m => TokenEstimates.CodePoints(m.Content)),
            record.PromptTokens!.Value - (TokenEstimates.MessageOverheadTokens * record.Messages.Count));
        var outputSample = overflow ? null : Sample(language, TokenEstimates.CodePoints(record.Response),
            (record.CompletionTokens ?? 0) - (record.ReasoningTokens ?? 0));
        if (!overflow && promptSample is null && outputSample is null)
        {
            return false;
        }
        double? prompt = null;
        var promptCount = 0;
        double? output = null;
        var outputCount = 0;
        var overflows = 0;
        await using (var find = connection.Command(
            """
            SELECT prompt_ratio, prompt_samples, output_ratio, output_samples, overflows FROM token_calibrations
            WHERE provider_id = $provider AND model = $model AND language = $language
            """, transaction).With("$provider", record.ProviderId).With("$model", record.RequestedModel).With("$language", language))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                (promptCount, outputCount, overflows) = (reader.GetInt32(1), reader.GetInt32(3), reader.GetInt32(4));
                prompt = promptCount > 0 ? reader.GetDouble(0) : null;
                output = reader.IsDBNull(2) ? null : reader.GetDouble(2);
            }
        }
        if (overflow)
        {
            // The prompts sized by the estimate did not fit: start again from the seed (and, if it happens again, size below it).
            (prompt, promptCount) = (null, 0);
            overflows++;
        }
        if (promptSample is { } p)
        {
            prompt = TokenEstimates.Smoothed(language, prompt, promptCount, p);
            promptCount++;
        }
        if (outputSample is { } o)
        {
            output = TokenEstimates.Smoothed(language, output, outputCount, o);
            outputCount++;
        }
        await using (var upsert = connection.Command(
            """
            INSERT INTO token_calibrations (provider_id, model, language, prompt_ratio, prompt_samples, output_ratio, output_samples, overflows, updated_at)
            SELECT $provider, $model, $language, $prompt, $promptCount, $output, $outputCount, $overflows, $now WHERE EXISTS (SELECT 1 FROM providers WHERE id = $provider)
            ON CONFLICT (provider_id, model, language) DO UPDATE SET prompt_ratio = excluded.prompt_ratio, prompt_samples = excluded.prompt_samples,
                output_ratio = excluded.output_ratio, output_samples = excluded.output_samples, overflows = excluded.overflows, updated_at = excluded.updated_at
            """, transaction)
            .With("$provider", record.ProviderId).With("$model", record.RequestedModel).With("$language", language)
            .With("$prompt", prompt ?? TokenEstimates.Seed(language)).With("$promptCount", promptCount).With("$output", output)
            .With("$outputCount", outputCount).With("$overflows", overflows).With("$now", AdventureStore.Timestamp(clock.GetUtcNow())))
        {
            await upsert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Whether a successful call's reported prompt and reply tokens together reach the context of the model it ran on (the narration model's for
    /// the DM's calls, the utility model's for the rest): the estimate it was sized by was too high. What the call asked for is no sign: a call
    /// that asked for a long reply and got a short one did not fill anything.
    /// </summary>
    private async Task<bool> FillsContextAsync(CallRecord record, CancellationToken ct)
    {
        if (record.Outcome != CallOutcomes.Ok || record.UsageEstimated || record.PromptTokens is not { } prompt
            || record.CompletionTokens is not { } reply)
        {
            return false;
        }
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT context_size, COALESCE(utility_context_size, context_size) FROM providers WHERE id = $id")
            .With("$id", record.ProviderId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return false;
        }
        var narration = record.Call.Purpose is LlmPurposes.DmTurn or LlmPurposes.Regeneration or LlmPurposes.Opening or LlmPurposes.Bible;
        return prompt + reply >= reader.GetInt32(narration ? 0 : 1);
    }

    /// <summary>Whether the server refused the call's prompt as too long for its context: a classified overflow, or an HTTP 400 that names the context.</summary>
    private static bool IsOverflow(CallRecord record) =>
        record.Outcome == LlmErrors.ContextOverflow
        || (record.Outcome == LlmErrors.HttpError && record.HttpStatus == 400 && (record.Error?.Contains("context", StringComparison.OrdinalIgnoreCase) ?? false));

    /// <summary>Characters per token of one text, or null when there is nothing to measure or the ratio is outside the language's bounds.</summary>
    private static double? Sample(string language, int chars, int tokens)
    {
        if (chars <= 0 || tokens <= 0)
        {
            return null;
        }
        var ratio = (double)chars / tokens;
        var (lowest, highest) = TokenEstimates.Bounds(language);
        return ratio >= lowest && ratio <= highest ? ratio : null;
    }
}
