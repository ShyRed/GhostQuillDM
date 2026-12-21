using System.Globalization;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>
/// The prompts that ask the utility model for an action's condensed version (#23, ADR-0016), from the templates of the adventure
/// language, and the rules its replies must meet. The action is player-written, so it is fenced like in the DM's prompts (spec §9).
/// An action too long for one prompt on the provider's context is condensed in parts (<see cref="Split"/>).
/// </summary>
public static class CondensePrompts
{
    /// <summary>The most parts an action is split into; a longer one cannot be condensed on that context.</summary>
    public const int MaxParts = 32;

    /// <summary>
    /// How long a condensed version the model is asked for: four fifths of the <paramref name="limit"/>, since models do not count
    /// characters exactly.
    /// </summary>
    public static int Target(int limit) => Math.Max(1, limit * 4 / 5);

    /// <summary>
    /// The longest reply that is accepted and stored: a fifth over the <paramref name="limit"/>. The DM prompt cuts a condensed version
    /// longer than the action's share, which still keeps more than cutting the full text.
    /// </summary>
    public static int Accepted(int limit) => limit * 5 / 4;

    /// <summary>
    /// The reply's token cap: the accepted length in tokens by the cautious estimate of <see cref="DmPrompts.CharsPerToken"/>, plus a
    /// little room. A reply that needs more is too long anyway.
    /// </summary>
    public static int MaxTokens(string language, int limit) => (int)Math.Ceiling(Accepted(limit) / DmPrompts.CharsPerToken(language)) + 64;

    /// <summary>
    /// The messages that ask for a condensed version of <paramref name="text"/>, at most <paramref name="limit"/> characters: the whole
    /// action, or part <paramref name="part"/> of <paramref name="parts"/>.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Messages(string language, string characterName, string text, int limit, int part = 1, int parts = 1)
    {
        var target = Target(limit).ToString(CultureInfo.InvariantCulture);
        var values = new Dictionary<string, string>
        {
            ["name"] = DmPrompts.UnfencedName(characterName),
            // Double quotes stay: there is only one action here to fake, and the model must see the dialogue as written.
            ["text"] = DmPrompts.Unfenced(text.Trim()),
            ["target"] = target,
        };
        if (parts > 1)
        {
            values["part"] = part.ToString(CultureInfo.InvariantCulture);
            values["parts"] = parts.ToString(CultureInfo.InvariantCulture);
        }
        return
        [
            new("system", PromptTemplates.Render(language, "condense-system", new Dictionary<string, string> { ["target"] = target })),
            new("user", PromptTemplates.Render(language, parts > 1 ? "condense-part-user" : "condense-user", values)),
        ];
    }

    /// <summary>
    /// How many characters of action text one condense prompt can hold on a context of <paramref name="contextSize"/> tokens (the utility
    /// model's, #19), by <paramref name="charsPerToken"/> (its calibration, ADR-0024; the language's seed without one): the context less the
    /// reply's tokens for <paramref name="limit"/>, the two messages' overhead and the instructions (measured with the longer, part template).
    /// At least 0.
    /// </summary>
    public static int Capacity(string language, string characterName, int contextSize, int limit, double? charsPerToken = null)
    {
        var instructions = Messages(language, characterName, "", limit, MaxParts, MaxParts).Sum(m => DmPrompts.Length(m.Content));
        var tokens = contextSize - MaxTokens(language, limit) - (2 * DmPrompts.MessageOverheadTokens);
        return Math.Max(0, (int)Math.Floor(tokens * (charsPerToken ?? DmPrompts.CharsPerToken(language))) - instructions);
    }

    /// <summary>
    /// Splits <paramref name="text"/> into parts of at most <paramref name="capacity"/> code points, front to back: each part fills the
    /// capacity up to the last paragraph break in it, else the last line break, sentence end or space, as long as that lies past half of
    /// an equal share of what is left (so no part comes out tiny); only a text without any of these is split inside a word (never inside
    /// a surrogate pair). The parts are therefore about capacity-sized, with a shorter tail, not of equal length. Null when that takes
    /// more than <see cref="MaxParts"/> parts: checked before splitting (the fewest parts possible) and after (boundaries can make more).
    /// </summary>
    public static List<string>? Split(string text, int capacity)
    {
        var total = DmPrompts.Length(text);
        if (capacity <= 0 || (total + capacity - 1) / capacity > MaxParts)
        {
            return null;
        }
        var parts = new List<string>();
        var rest = text;
        while (DmPrompts.Length(rest) > capacity)
        {
            var length = DmPrompts.Length(rest);
            var left = (length + capacity - 1) / capacity;
            // A boundary as late as the capacity allows, but not before half of an equal share of what is left.
            var share = Offset(rest, (length + left - 1) / left);
            var end = Boundary(rest, share / 2, Offset(rest, capacity));
            parts.Add(rest[..end].Trim());
            rest = rest[end..];
        }
        parts.Add(rest.Trim());
        List<string> kept = [.. parts.Where(p => p.Length > 0)];
        return kept.Count > MaxParts ? null : kept;
    }

    /// <summary>
    /// Where to end a part that must end by <paramref name="max"/> and should not end before <paramref name="from"/> (UTF-16 offsets):
    /// after the last paragraph break, line break, sentence end or space up to <paramref name="max"/> that lies at or after
    /// <paramref name="from"/>, in that order of preference; otherwise at <paramref name="max"/>.
    /// </summary>
    private static int Boundary(string text, int from, int max)
    {
        string[] breaks = ["\n\n", "\n", ". ", "! ", "? ", "… ", ".\n", "“ ", "\" ", " "];
        foreach (var mark in breaks)
        {
            var at = text.LastIndexOf(mark, Math.Max(0, max - mark.Length), StringComparison.Ordinal);
            if (at >= from && at + mark.Length <= max)
            {
                return at + mark.Length;
            }
        }
        // An offset from Offset never falls inside a surrogate pair.
        return max;
    }

    /// <summary>The UTF-16 offset after the first <paramref name="codePoints"/> code points of <paramref name="text"/>.</summary>
    private static int Offset(string text, int codePoints)
    {
        var at = 0;
        for (var n = 0; n < codePoints && at < text.Length; n++)
        {
            at += char.IsSurrogatePair(text, at) ? 2 : 1;
        }
        return at;
    }

    /// <summary>
    /// The model's reply as a condensed version: trimmed, without an echoed <c>&lt;action&gt;</c> fence, bidirectional overrides or
    /// control characters (line breaks and tabs stay), and with any angle brackets left in it turned into look-alikes, as the DM's
    /// prompt shows them, so "what the DM read" shows no tag the DM did not see. Null when nothing is left.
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
        text = DmPrompts.Unfenced(Feed.OocText.Clean(string.Concat(text.Where(c => !char.IsControl(c) || c is '\n' or '\t'))));
        return Feed.OocText.HasVisibleText(text) ? text : null;
    }
}
