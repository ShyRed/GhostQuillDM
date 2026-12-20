using System.Globalization;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>
/// The prompt that asks the utility model for an action's condensed version (#23, ADR-0016), from the templates of the adventure
/// language, and the checks its reply must pass. The action is player-written, so it is fenced like in the DM's prompts (spec §9).
/// </summary>
public static class CondensePrompts
{
    /// <summary>
    /// How long a condensed version the model is asked for: four fifths of the <paramref name="limit"/>, since models do not count
    /// characters exactly; a reply up to the limit itself is accepted.
    /// </summary>
    public static int Target(int limit) => Math.Max(1, limit * 4 / 5);

    /// <summary>
    /// The reply's token cap: the limit in tokens by the cautious estimate of <see cref="DmPrompts.CharsPerToken"/>, plus a little room.
    /// A reply that needs more is too long anyway.
    /// </summary>
    public static int MaxTokens(string language, int limit) => (int)Math.Ceiling(limit / DmPrompts.CharsPerToken(language)) + 64;

    /// <summary>The messages that ask for a condensed version of <paramref name="text"/>, at most <paramref name="limit"/> characters.</summary>
    public static IReadOnlyList<ChatMessage> Messages(string language, string characterName, string text, int limit)
    {
        var target = Target(limit).ToString(CultureInfo.InvariantCulture);
        return
        [
            new("system", PromptTemplates.Render(language, "condense-system", new Dictionary<string, string> { ["target"] = target })),
            new("user", PromptTemplates.Render(language, "condense-user", new Dictionary<string, string>
            {
                ["name"] = DmPrompts.UnfencedName(characterName),
                // Double quotes stay: there is only one action here to fake, and the model must see the dialogue as written.
                ["text"] = DmPrompts.Unfenced(text.Trim()),
                ["target"] = target,
            })),
        ];
    }

    /// <summary>
    /// The model's reply as a condensed version: trimmed, without an echoed <c>&lt;action&gt;</c> fence, bidirectional overrides or
    /// control characters (line breaks and tabs stay). Null when nothing is left.
    /// </summary>
    public static string? Clean(string reply)
    {
        var text = reply.Trim();
        if (text.StartsWith("<action", StringComparison.Ordinal) && text.IndexOf('>') is var open and > 0)
        {
            text = text[(open + 1)..];
        }
        if (text.EndsWith("</action>", StringComparison.Ordinal))
        {
            text = text[..^"</action>".Length];
        }
        text = Feed.OocText.Clean(string.Concat(text.Where(c => !char.IsControl(c) || c is '\n' or '\t')));
        return Feed.OocText.HasVisibleText(text) ? text : null;
    }
}
