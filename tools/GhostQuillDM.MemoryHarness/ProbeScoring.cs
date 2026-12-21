using System.Globalization;
using System.Text;

namespace GhostQuillDM.MemoryHarness;

/// <summary>How a probe's answer scored: the share of its keyword groups it names, and which groups it named (by their first keyword) and missed.</summary>
public sealed record ProbeScore(double Score, IReadOnlyList<string> Matched, IReadOnlyList<string> Missing);

/// <summary>
/// Scores a probe's answer by keywords (docs/memory-harness.md). A right answer names every keyword group once, by any of its keywords (aliases);
/// the score is the share of the groups it names, 0 to 1.
/// <list type="bullet">
/// <item>Texts are normalized as the server normalizes story names (<see cref="StoryNames.Normalize"/>: composed, no format characters) and split
/// into words: runs of letters, digits and combining marks, as the memory search splits them. Words compare ignoring case (umlauts fold, as for
/// story names).</item>
/// <item>A keyword of several words matches the same words in a row.</item>
/// <item>A small tolerance for inflection and typos: a keyword's word of at least <see cref="TolerantLength"/> letters also matches a word one
/// edit away (one letter added, dropped or changed: "Harwicks", "Schlüsseln", "Muller"). Shorter words must match exactly.</item>
/// </list>
/// </summary>
public static class ProbeScoring
{
    /// <summary>The fewest letters of a keyword's word that tolerate one edit.</summary>
    public const int TolerantLength = 5;

    public static ProbeScore Score(string answer, IReadOnlyList<IReadOnlyList<string>> expect)
    {
        var words = Words(answer);
        var matched = new List<string>();
        var missing = new List<string>();
        foreach (var group in expect)
        {
            (group.Any(k => Mentions(words, k)) ? matched : missing).Add(group[0]);
        }
        return new ProbeScore(expect.Count == 0 ? 0 : (double)matched.Count / expect.Count, matched, missing);
    }

    /// <summary>Whether <paramref name="text"/> names every group of <paramref name="groups"/>.</summary>
    public static bool NamesAll(string text, IReadOnlyList<IReadOnlyList<string>> groups)
    {
        var words = Words(text);
        return groups.All(g => g.Any(k => Mentions(words, k)));
    }

    /// <summary>Whether <paramref name="text"/> names <paramref name="keyword"/>.</summary>
    public static bool Mentions(string text, string keyword) => Mentions(Words(text), keyword);

    private static bool Mentions(IReadOnlyList<string> words, string keyword)
    {
        var wanted = Words(keyword);
        if (wanted.Count == 0)
        {
            return false;
        }
        return Enumerable.Range(0, Math.Max(0, words.Count - wanted.Count + 1)).Any(start => MatchesAt(words, wanted, start));
    }

    private static bool MatchesAt(IReadOnlyList<string> words, IReadOnlyList<string> wanted, int start) =>
        wanted.Select((w, i) => (Wanted: w, At: start + i)).All(x => Close(words[x.At], x.Wanted));

    /// <summary>Whether <paramref name="word"/> is <paramref name="wanted"/>, ignoring case, or one edit away when the wanted word is long enough.</summary>
    internal static bool Close(string word, string wanted)
    {
        if (string.Equals(word, wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var a = Letters(word);
        var b = Letters(wanted);
        return b.Length >= TolerantLength && Math.Abs(a.Length - b.Length) <= 1 && Distance(a, b) <= 1;
    }

    /// <summary>The words of a text, normalized as story names are (see <see cref="ProbeScoring"/>).</summary>
    internal static IReadOnlyList<string> Words(string text)
    {
        var normalized = StoryNames.Normalize(text);
        var words = new List<string>();
        var start = -1;
        for (var at = 0; at < normalized.Length;)
        {
            Rune.DecodeFromUtf16(normalized.AsSpan(at), out var rune, out var length);
            if (IsWord(rune))
            {
                start = start < 0 ? at : start;
            }
            else if (start >= 0)
            {
                words.Add(normalized[start..at]);
                start = -1;
            }
            at += length;
        }
        if (start >= 0)
        {
            words.Add(normalized[start..]);
        }
        return words;
    }

    /// <summary>Letters, digits and combining marks make up words (as for the memory search and the alias trigger).</summary>
    internal static bool IsWord(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    /// <summary>The word's code points, each in lower case.</summary>
    private static int[] Letters(string word) => [.. word.EnumerateRunes().Select(r => Rune.ToLowerInvariant(r).Value)];

    /// <summary>The edit distance (Levenshtein) of two short words.</summary>
    private static int Distance(int[] a, int[] b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
