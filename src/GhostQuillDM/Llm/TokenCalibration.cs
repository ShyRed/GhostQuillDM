using GhostQuillDM.Adventures;
using GhostQuillDM.Data;

namespace GhostQuillDM.Llm;

/// <summary>
/// A provider model's calibration in one adventure language (ADR-0025), as admins see it: the measured characters per token of its prompts
/// and of its replies (reasoning left out), each with the number of calls it was measured from.
/// </summary>
public sealed record CalibrationView(string Model, string Language, double PromptCharsPerToken, int PromptSamples, double? OutputCharsPerToken,
    int OutputSamples, DateTimeOffset UpdatedAt);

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

    /// <summary>The share a calibrated ratio is lowered by before it sizes a prompt, for the variance between prompts.</summary>
    public const double SafetyMargin = 0.1;

    /// <summary>The bounds of a calibrated ratio: no tokenizer of a supported model packs fewer or more characters into a token.</summary>
    public const double MinRatio = 1.5;

    public const double MaxRatio = 6.0;

    /// <summary>
    /// The bounds of one plausible sample. A sample outside them (a server that reports made-up or partial usage) is not a measurement and
    /// is ignored rather than clamped.
    /// </summary>
    public const double MinSample = 1.0;

    public const double MaxSample = 10.0;

    /// <summary>
    /// The weight of a new sample once the running mean has settled: the first samples are averaged (weight 1/n), later ones smoothed with this
    /// weight, so the estimate follows a model's real ratio quickly and one odd prompt moves it little.
    /// </summary>
    public const double Smoothing = 0.2;

    /// <summary>The seed before any calibration: the lowest ratio measured per language, less a little (research §5).</summary>
    public static double Seed(string language) => language == "de" ? 2.7 : 3.2;

    /// <summary>
    /// The characters per token a prompt is sized by: the seed, or the calibrated ratio less <see cref="SafetyMargin"/>, rounded down to a
    /// twentieth, so the small moves of a settled estimate rarely change a budget (and the prompt's prefix with it).
    /// </summary>
    public static double Effective(string language, double? calibrated) =>
        calibrated is { } ratio ? Math.Floor(Math.Clamp(ratio, MinRatio, MaxRatio) * (1 - SafetyMargin) * 20) / 20 : Seed(language);

    /// <summary>The estimate after <paramref name="sample"/>, given the estimate so far and how many samples it was made from.</summary>
    internal static double Smoothed(double? current, int samples, double sample)
    {
        if (current is not { } before || samples <= 0)
        {
            return Math.Clamp(sample, MinRatio, MaxRatio);
        }
        var weight = Math.Max(Smoothing, 1.0 / (samples + 1));
        return Math.Clamp(before + (weight * (sample - before)), MinRatio, MaxRatio);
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
    /// <summary>The calls that calibrate: the DM's (on the narration model) and the Archivist's (on the utility model), in an adventure language.</summary>
    private static readonly HashSet<string> Calibrating =
        [LlmPurposes.DmTurn, LlmPurposes.Regeneration, LlmPurposes.Opening, LlmPurposes.Bible, LlmPurposes.Archivist];

    /// <summary>The characters per token to size a prompt in <paramref name="language"/> for <paramref name="model"/> of the provider by.</summary>
    public async Task<double> CharsPerTokenAsync(long providerId, string model, string language, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            "SELECT prompt_ratio FROM token_calibrations WHERE provider_id = $provider AND model = $model AND language = $language")
            .With("$provider", providerId).With("$model", model).With("$language", language);
        return TokenEstimates.Effective(language, await find.ExecuteScalarAsync(ct) is double ratio ? ratio : null);
    }

    /// <summary>The provider's calibrations, by model and language.</summary>
    public async Task<List<CalibrationView>> ListAsync(long providerId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT model, language, prompt_ratio, prompt_samples, output_ratio, output_samples, updated_at FROM token_calibrations
            WHERE provider_id = $provider ORDER BY model, language
            """).With("$provider", providerId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var list = new List<CalibrationView>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new CalibrationView(reader.GetString(0), reader.GetString(1), reader.GetDouble(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetDouble(4), reader.GetInt32(5), AdventureStore.ParseTime(reader.GetString(6))));
        }
        return list;
    }

    /// <summary>
    /// Calibrates from one finished call: a successful DM or Archivist call of an adventure whose server reported its usage. The prompt's
    /// code points over its prompt tokens less <see cref="TokenEstimates.MessageOverheadTokens"/> per message, and the reply's code points over
    /// its completion tokens less the reasoning tokens (a reasoning model's thinking is not reply text). Implausible samples are ignored.
    /// Returns whether anything was stored.
    /// </summary>
    public async Task<bool> ObserveAsync(CallRecord record, CancellationToken ct = default)
    {
        if (record.Outcome != CallOutcomes.Ok || record.UsageEstimated || record.Call.AdventureId is not { } adventureId
            || !Calibrating.Contains(record.Call.Purpose) || record.PromptTokens is not { } promptTokens)
        {
            return false;
        }
        var promptSample = Sample(record.Messages.Sum(m => TokenEstimates.CodePoints(m.Content)),
            promptTokens - (TokenEstimates.MessageOverheadTokens * record.Messages.Count));
        var outputSample = Sample(TokenEstimates.CodePoints(record.Response), (record.CompletionTokens ?? 0) - (record.ReasoningTokens ?? 0));
        if (promptSample is null && outputSample is null)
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
        double? prompt = null;
        var promptCount = 0;
        double? output = null;
        var outputCount = 0;
        await using (var find = connection.Command(
            """
            SELECT prompt_ratio, prompt_samples, output_ratio, output_samples FROM token_calibrations
            WHERE provider_id = $provider AND model = $model AND language = $language
            """, transaction).With("$provider", record.ProviderId).With("$model", record.RequestedModel).With("$language", language))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                (prompt, promptCount) = (reader.GetDouble(0), reader.GetInt32(1));
                (output, outputCount) = (reader.IsDBNull(2) ? null : reader.GetDouble(2), reader.GetInt32(3));
            }
        }
        if (promptSample is { } p)
        {
            prompt = TokenEstimates.Smoothed(prompt, promptCount, p);
            promptCount++;
        }
        if (outputSample is { } o)
        {
            output = TokenEstimates.Smoothed(output, outputCount, o);
            outputCount++;
        }
        await using (var upsert = connection.Command(
            """
            INSERT INTO token_calibrations (provider_id, model, language, prompt_ratio, prompt_samples, output_ratio, output_samples, updated_at)
            SELECT $provider, $model, $language, $prompt, $promptCount, $output, $outputCount, $now WHERE EXISTS (SELECT 1 FROM providers WHERE id = $provider)
            ON CONFLICT (provider_id, model, language) DO UPDATE SET prompt_ratio = excluded.prompt_ratio, prompt_samples = excluded.prompt_samples,
                output_ratio = excluded.output_ratio, output_samples = excluded.output_samples, updated_at = excluded.updated_at
            """, transaction)
            .With("$provider", record.ProviderId).With("$model", record.RequestedModel).With("$language", language)
            .With("$prompt", prompt ?? TokenEstimates.Seed(language)).With("$promptCount", promptCount).With("$output", output)
            .With("$outputCount", outputCount).With("$now", AdventureStore.Timestamp(clock.GetUtcNow())))
        {
            await upsert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>Characters per token of one text, or null when there is nothing to measure or the ratio is implausible.</summary>
    private static double? Sample(int chars, int tokens)
    {
        if (chars <= 0 || tokens <= 0)
        {
            return null;
        }
        var ratio = (double)chars / tokens;
        return ratio is >= TokenEstimates.MinSample and <= TokenEstimates.MaxSample ? ratio : null;
    }
}
