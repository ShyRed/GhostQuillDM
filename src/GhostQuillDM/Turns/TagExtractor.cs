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
/// The fallback for a DM turn whose tags did not parse or that ended in the middle of a tag (ADR-0019): one call to the provider's utility
/// model, a background LLM job like condensing (ADR-0016), asks for the turn's tags in the fixed format and parses its reply like a DM turn.
/// It runs as part of the attempt's background work, before the attempt is recorded, so the attempt carries the tags (or the failure) from
/// the moment it can become final. Its prompt holds only the DM's own reply, which is no player text.
/// </summary>
public sealed class TagExtractor(ProviderStore providers, LlmGateway llm, IOptions<GhostQuillOptions> options, ILogger<TagExtractor> logger)
{
    /// <summary>The longest reply the call asks for, in tokens: a few dozen tag lines.</summary>
    internal const int MaxTokens = 600;

    /// <summary>
    /// The tags of <paramref name="reply"/>, the DM's whole reply with its broken tags, read by the utility model; no tags and
    /// <see cref="MechanicsErrors.Unreadable"/> when the call fails or its reply does not parse either. Null when cancelled (the adventure was
    /// finished or deleted, or the server stops): nothing is recorded then.
    /// </summary>
    public async Task<ExtractedTags?> ExtractAsync(long providerId, long adventureId, string language, string reply, CancellationToken cancel)
    {
        var text = new StringBuilder();
        try
        {
            if (await providers.GetUtilityTargetAsync(providerId, cancel) is not { } target)
            {
                return ExtractedTags.Unreadable;
            }
            IReadOnlyList<ChatMessage> messages =
            [
                new("system", PromptTemplates.Text(language, "extract-system")),
                new("user", PromptTemplates.Render(language, "extract-user", new Dictionary<string, string> { ["text"] = reply })),
            ];
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Background, adventureId, messages, MaxTokens,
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
            logger.LogWarning("Extracting the mechanical tags of a DM turn of adventure {Adventure} failed: {Code}", adventureId, ex.Code);
            return ExtractedTags.Unreadable;
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("The utility model's provider for adventure {Adventure} cannot be reached to extract mechanical tags.", adventureId);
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
        if (parsed.Malformed)
        {
            logger.LogWarning("The utility model's mechanical tags for a DM turn of adventure {Adventure} do not parse either.", adventureId);
            return ExtractedTags.Unreadable;
        }
        logger.LogInformation("The utility model extracted {Count} mechanical tag(s) of a DM turn of adventure {Adventure}.", parsed.Tags.Count, adventureId);
        return new ExtractedTags(parsed.Tags, null);
    }
}
