using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Llm;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>What the utility model made of a turn whose tags did not parse: the tags, or the error code it failed with.</summary>
public sealed record ExtractedTags(IReadOnlyList<MechanicalTag> Tags, string? Error)
{
    public static ExtractedTags Unreadable => new([], MechanicsErrors.Unreadable);
}

/// <summary>Error codes of mechanical tags (ADR-0019); the browser translates them.</summary>
public static class MechanicsErrors
{
    /// <summary>A DM turn held something tag-like that neither parsing nor the utility model could read: it changes no character sheet.</summary>
    public const string Unreadable = "mechanics_unreadable";

    /// <summary>The host's edit holds something tag-like that is not a tag line in the fixed format.</summary>
    public const string InvalidTag = "invalid_mechanical_tag";
}

/// <summary>
/// The fallback for a DM turn with tags that did not parse or that ended in the middle of a tag (ADR-0019): one call to the provider's
/// utility model rewrites the broken tags in the fixed format, and its reply is parsed like a DM turn. The tags that did parse are kept as they
/// are. It runs as part of the attempt's background work, before the attempt is recorded, so the attempt carries the tags (or the failure)
/// from the moment it can become final; players wait for it, so it is an interactive LLM job with the DM's call timeout. The DM's narration
/// may echo player text, so the prompt fences it as data, with its angle brackets neutralised, and tells the model to ignore instructions in
/// it. The prompt fits the utility model's context (#19, <see cref="Provider.UtilityContext"/>, by its calibration): a narration too long for it
/// keeps its end, where the tag lines are.
/// </summary>
public sealed class TagExtractor(ProviderStore providers, TokenCalibrationStore calibration, LlmGateway llm, IOptions<GhostQuillOptions> options,
    ILogger<TagExtractor> logger)
{
    /// <summary>The longest reply the call asks for, in tokens: a few dozen tag lines (at most a quarter of the utility model's context).</summary>
    internal const int MaxTokens = 600;

    /// <summary>
    /// The <paramref name="broken"/> tags of a DM turn rewritten by the utility model, given the turn's <paramref name="narration"/> as
    /// context; no tags and <see cref="MechanicsErrors.Unreadable"/> when the call fails, its reply does not parse either, or it has no tag at
    /// all (the turn held something tag-like, so the host is told). Null when cancelled (the adventure was finished or deleted, or the server
    /// stops): nothing is recorded then.
    /// </summary>
    public async Task<ExtractedTags?> ExtractAsync(long providerId, TurnJob attempt, string language, string narration, IReadOnlyList<string> broken,
        CancellationToken cancel)
    {
        var adventureId = attempt.AdventureId;
        var text = new StringBuilder();
        try
        {
            if (await providers.GetUtilityTargetAsync(providerId, cancel) is not { } target
                || await providers.GetAsync(providerId, cancel) is not { } provider)
            {
                return ExtractedTags.Unreadable;
            }
            var maxTokens = Math.Min(MaxTokens, provider.UtilityContext / 4);
            var perToken = await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, language, cancel);
            var messages = Messages(language, narration, broken, provider.UtilityContext, maxTokens, perToken);
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Interactive,
                new LlmCallInfo(LlmPurposes.TagExtraction, attempt.AdventureId, attempt.Round, attempt.Attempt), messages, maxTokens,
                options.Value.LlmCallTimeout, cancel))
            {
                if (item is LlmTextDelta delta)
                {
                    text.Append(delta.Text);
                }
            }
        }
        catch (LlmException ex)
        {
            // Only the code: the provider's message is remote text and stays out of the log.
            if (!LlmFailures.LoggedByGateway(ex))
            {
                logger.LogWarning("Extracting the mechanical tags of a DM turn of adventure {Adventure} failed: {Code}", adventureId, ex.Code);
            }
            return ExtractedTags.Unreadable;
        }
        catch (HttpRequestException)
        {
            // Always logged by the gateway (LlmFailures.LoggedByGateway).
            return ExtractedTags.Unreadable;
        }
        catch (CryptographicException)
        {
            return ExtractedTags.Unreadable;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
        var parsed = MechanicalTags.Parse(text.ToString());
        if (parsed.Malformed || parsed.Tags.Count == 0)
        {
            logger.LogWarning("The utility model's mechanical tags for a DM turn of adventure {Adventure} do not parse either, or there are none.", adventureId);
            return ExtractedTags.Unreadable;
        }
        logger.LogInformation("The utility model extracted {Count} mechanical tag(s) of a DM turn of adventure {Adventure}.", parsed.Tags.Count, adventureId);
        return new ExtractedTags(parsed.Tags, null);
    }

    /// <summary>
    /// The extraction's messages, the narration cut from its start (keeping its end, with the tag lines) when the prompt would not fit
    /// <paramref name="contextSize"/> less the reply's <paramref name="maxTokens"/>.
    /// </summary>
    internal static IReadOnlyList<ChatMessage> Messages(string language, string narration, IReadOnlyList<string> broken, int contextSize, int maxTokens,
        double charsPerToken)
    {
        IReadOnlyList<ChatMessage> Build(string text) =>
        [
            new("system", PromptTemplates.Text(language, "extract-system")),
            new("user", PromptTemplates.Render(language, "extract-user", new Dictionary<string, string>
            {
                ["text"] = Fenced(text),
                ["broken"] = Fenced(string.Join("\n", broken)),
            })),
        ];
        var budget = (int)Math.Floor((contextSize - maxTokens - (2 * TokenEstimates.MessageOverheadTokens)) * charsPerToken);
        var room = budget - Build("").Sum(m => DmPrompts.Length(m.Content));
        return Build(DmPrompts.Length(narration) <= room
            ? narration
            : DmPrompts.CutStart(narration, Math.Max(0, room), PromptTemplates.Text(language, "cut-marker")));
    }

    /// <summary>Text for the prompt's <c>&lt;dm-turn&gt;</c> and <c>&lt;broken-tags&gt;</c> fences: no angle bracket in it can close them.</summary>
    private static string Fenced(string text) => text.Replace('<', '‹').Replace('>', '›');
}
