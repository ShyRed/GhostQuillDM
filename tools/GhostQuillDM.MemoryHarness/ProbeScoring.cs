using System.Buffers;
using System.Text;
using GhostQuillDM.Memory;

namespace GhostQuillDM.MemoryHarness;

/// <summary>How a probe's answer scored: the share of its keyword groups it names, and which groups it named (by their first keyword) and missed.</summary>
public sealed record ProbeScore(double Score, IReadOnlyList<string> Matched, IReadOnlyList<string> Missing);

/// <summary>
/// Scores a probe's answer by keywords (docs/memory-harness.md). A right answer names every keyword group once, by any of its keywords (aliases);
/// the score is the share of the groups it names, 0 to 1.
/// <list type="bullet">
/// <item>Texts are normalized as the server normalizes story names (<see cref="StoryNames.Normalize"/>: composed, no format characters) and split
/// into words as the memory search splits them (<see cref="MemorySearch.Words"/>). Words compare ignoring case (umlauts fold, as for story names).</item>
/// <item>A keyword of several words matches the same words in a row ("left hand", "graue Möwen weinen").</item>
/// <item>Inflection: a keyword's word written with a capital (a name, a German noun) also matches itself with an ending of <see cref="Endings"/>
/// ("Martas", "Venns", "Sefas", "Stufen"), at any length. A word in lower case does not ("stolen" is not "stole"), nor does a function word.</item>
/// <item>Capitals: a keyword's word written with a capital matches a word in lower case only exactly ("marta", as small models write names), never
/// inflected or with a typo ("cranes" are not "Crane", nor "lanterns" the "Lantern"). In German, a keyword of one lower-case word is no noun, so it
/// does not match a word with a capital ("Stahl", steel, is not "stahl", stole) unless its place explains the capital (<see cref="Read"/>).</item>
/// <item>A small tolerance for typos: a keyword's word of at least <see cref="TolerantLength"/> letters also matches a word one edit away that
/// starts with the same letter ("Muller", "Harwik"), unless either word is a function word of German or English. Shorter words match exactly (but
/// for their endings), so "star" is not "stair" nor "hard" "shard": a script lists the variants it accepts as aliases.</item>
/// </list>
/// </summary>
public static class ProbeScoring
{
    /// <summary>The fewest letters of a keyword's word that tolerate one edit.</summary>
    public const int TolerantLength = 6;

    /// <summary>The endings of German and English inflection a keyword's word may take: genitive and plural.</summary>
    public static readonly IReadOnlyList<string> Endings = ["s", "es", "n", "en"];

    /// <summary>What ends a sentence or may announce one, so the next word has a capital whatever it is.</summary>
    private static readonly SearchValues<char> SentenceStarts = SearchValues.Create(".!?…:([–—");

    /// <summary>Quotation marks; one right before a word opens a quotation.</summary>
    private static readonly SearchValues<char> Quotes = SearchValues.Create("\"'„“”»«‚‘›‹");

    /// <summary>A word of a text; <paramref name="Noun"/>: written with a capital that its place does not explain, as German writes nouns.</summary>
    private readonly record struct Word(string Text, bool Noun);

    /// <summary>The score of <paramref name="answer"/>, written in <paramref name="language"/>, against the keyword groups of a probe.</summary>
    public static ProbeScore Score(string answer, IReadOnlyList<IReadOnlyList<string>> expect, string language)
    {
        var words = Read(answer, language);
        var matched = new List<string>();
        var missing = new List<string>();
        foreach (var group in expect)
        {
            (group.Any(k => Mentions(words, k)) ? matched : missing).Add(group[0]);
        }
        return new ProbeScore(expect.Count == 0 ? 0 : (double)matched.Count / expect.Count, matched, missing);
    }

    /// <summary>Whether <paramref name="text"/>, written in <paramref name="language"/>, names any of <paramref name="keywords"/>; <paramref name="exact"/>: without endings or typos.</summary>
    public static bool NamesAny(string text, IReadOnlyList<string> keywords, string language, bool exact = false) =>
        FirstNamed(text, keywords, language, exact) is not null;

    /// <summary>Which word of <paramref name="text"/> (from 0) is the first that names any of <paramref name="keywords"/>; null when none does.</summary>
    internal static int? FirstNamed(string text, IReadOnlyList<string> keywords, string language, bool exact = false)
    {
        var words = Read(text, language);
        return keywords.Select(k => FirstAt(words, k, exact)).Min();
    }

    private static bool Mentions(IReadOnlyList<Word> words, string keyword) => FirstAt(words, keyword, exact: false) is not null;

    private static int? FirstAt(IReadOnlyList<Word> words, string keyword, bool exact)
    {
        var wanted = Words(keyword);
        return wanted.Count == 0 ? null
            : Enumerable.Range(0, Math.Max(0, words.Count - wanted.Count + 1)).Where(start => MatchesAt(words, wanted, start, exact))
                .Select(start => (int?)start).FirstOrDefault();
    }

    private static bool MatchesAt(IReadOnlyList<Word> words, IReadOnlyList<string> wanted, int start, bool exact)
    {
        // A phrase is itself however a model capitalizes it ("die Linke Hand"); a single word in lower case is no noun.
        var otherWord = wanted.Count == 1 && words[start].Noun && char.IsLower(wanted[0][0]);
        return !otherWord && wanted.Select((w, i) => (Wanted: w, At: start + i)).All(x => exact
            ? string.Equals(words[x.At].Text, x.Wanted, StringComparison.OrdinalIgnoreCase) : Close(words[x.At].Text, x.Wanted));
    }

    /// <summary>Whether <paramref name="word"/> is <paramref name="wanted"/>, ignoring case, or within the tolerance (see <see cref="ProbeScoring"/>).</summary>
    internal static bool Close(string word, string wanted)
    {
        if (string.Equals(word, wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (char.IsUpper(wanted[0]) && char.IsLower(word[0]))
        {
            // A name written small is still the name; a longer or other word written small is a common one.
            return false;
        }
        if (char.IsUpper(wanted[0]) && !FunctionWord(wanted) && word.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)
            && Endings.Contains(word[wanted.Length..], StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }
        var a = Letters(word);
        var b = Letters(wanted);
        return b.Length >= TolerantLength && a.Length > 0 && a[0] == b[0] && Math.Abs(a.Length - b.Length) <= 1 && !FunctionWord(word) && !FunctionWord(wanted)
            && Distance(a, b) <= 1;
    }

    /// <summary>The words of a text, normalized as story names are (see <see cref="ProbeScoring"/>).</summary>
    internal static IReadOnlyList<string> Words(string text) => [.. MemorySearch.Words(StoryNames.Normalize(text))];

    /// <summary>
    /// The words of a text in <paramref name="language"/>, each with whether it is written as a German noun: with a capital (not all in capitals)
    /// that its place does not explain. The first word of a line, a sentence (also after a colon, a dash or an opening bracket) or a quotation has a capital whatever it is. In
    /// other languages no word is: a capital there is a title or a name.
    /// </summary>
    private static List<Word> Read(string text, string language)
    {
        var read = new List<Word>();
        foreach (var line in text.Split('\n').Select(StoryNames.Normalize))
        {
            var end = 0;
            foreach (var word in MemorySearch.Words(line))
            {
                var start = line.IndexOf(word, end, StringComparison.Ordinal);
                var gap = line.AsSpan(end, start - end);
                var opens = end == 0 || gap.ContainsAny(SentenceStarts) || Quotes.Contains(gap[^1]);
                read.Add(new Word(word, language == "de" && !opens && char.IsUpper(word[0]) && word.Any(char.IsLower)));
                end = start + word.Length;
            }
        }
        return read;
    }

    private static bool FunctionWord(string word) => MemorySearch.StopWord(word, "de") || MemorySearch.StopWord(word, "en");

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
