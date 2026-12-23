using GhostQuillDM.Memory;

namespace GhostQuillDM.Turns;

/// <summary>Ends a text that a model did not finish (#87).</summary>
public static class CutOffText
{
    /// <summary>What may stand between a sentence's end and the space after it: quotes, brackets and Markdown's emphasis.</summary>
    private const string Closers = ".!?…\"')]”“’‘»«*_";

    /// <summary>Longer abbreviations of English and German prose that rarely end a sentence; the shorter ones <see cref="SecretText.Abbreviated"/> knows.</summary>
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "approx", "bspw", "bzw", "ca", "capt", "evtl", "geb", "ggf", "inkl", "mrs", "prof", "sgt", "sog", "vgl", "vs",
    };

    /// <summary>
    /// <paramref name="text"/> up to its last complete sentence or line, whichever ends later, without the white space after it; empty when nothing in
    /// it is complete. A line is complete once its line break is there: headings and list items need no full stop. In the last line a sentence ends as
    /// <see cref="SecretText.Sentences"/> has it (also before closing emphasis), but not after an abbreviation, nor where a small letter goes on
    /// (<c>„Geh!“ sagte sie</c>), and by the same rules where the text breaks off: a dot after "3" or "Dr" there is no end. In doubt the text gets
    /// shorter, never half a sentence longer. Every end is a character of its own, so no surrogate pair is parted.
    /// </summary>
    public static string Ended(string text)
    {
        var line = text.LastIndexOf('\n') + 1;
        for (var at = text.Length - 1; at >= line; at--)
        {
            if (text[at] is '.' or '!' or '?' or '…' && SentenceEnd(text, line, at) is { } end)
            {
                return text[..end];
            }
        }
        return text[..line].TrimEnd();
    }

    /// <summary>Where the sentence that the mark at <paramref name="at"/> may end is over, its closing quotes included; null when it goes on.</summary>
    private static int? SentenceEnd(string text, int line, int at)
    {
        var end = at + 1;
        while (end < text.Length && Closers.Contains(text[end]))
        {
            end++;
        }
        if (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            return null;
        }
        if (text[at] == '.' && (SecretText.Abbreviated(text, line, at) || AbbreviatedWord(text.AsSpan(line, at - line))))
        {
            return null;
        }
        var next = end;
        while (next < text.Length && (char.IsWhiteSpace(text[next]) || text[next] is '*' or '_'))
        {
            next++;
        }
        return next < text.Length && char.IsLower(text[next]) ? null : end;
    }

    /// <summary>Whether the text before a dot ends in a longer abbreviation or a Roman number ("Ludwig XIV.").</summary>
    private static bool AbbreviatedWord(ReadOnlySpan<char> before)
    {
        var from = before.Length;
        while (from > 0 && char.IsLetter(before[from - 1]))
        {
            from--;
        }
        var word = before[from..];
        return word.Length > 0 && (Abbreviations.Contains(word.ToString()) || word.IndexOfAnyExcept("IVXLC") < 0);
    }
}
