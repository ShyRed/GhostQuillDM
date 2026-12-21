using System.Globalization;
using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// The full-text queries of the memory retrieval (#20, ADR-0011, ADR-0026), built from what a DM turn is about. Pure: no database.
/// <list type="bullet">
/// <item>The text is normalized as story names are (<see cref="StoryNames.Normalize"/>), as the index is (migration 0019), and read up to
/// <see cref="MaxQueryLength"/> code points: this round's actions first, so they count most.</item>
/// <item>Its words are runs of letters, digits and combining marks; anything else separates them. A word is a term when it has
/// <see cref="MinTermLength"/> to <see cref="MaxTermLength"/> code points and is no stop word of the adventure language (#18's lists,
/// <see cref="CardRules.StopWord"/>) nor a word of a player character's name (the player characters are in every round and most memories, so
/// their names tell nothing about what a round is about); each term once, ignoring case, at most <see cref="MaxTerms"/>, in the order they first
/// appear.</item>
/// <item>A term is searched by its stem (<see cref="Stem"/>): the words table finds words that start with it (a prefix query), the trigram
/// table texts that hold it anywhere (a stem of <see cref="MinTrigramLength"/> code points or more), so inflected forms ("Drachen" for "Drache", "dragons" for "dragon") and the parts of German compounds
/// ("Höhle" in "Drachenhöhle") are found. Case and diacritics are folded by the tokenizers, on both sides.</item>
/// <item>Player text never reaches FTS5's query syntax: a term holds word characters only, and goes in as a string in double quotes (any
/// double quote doubled), so no operator (<c>AND</c>, <c>OR</c>, <c>NOT</c>, <c>NEAR</c>), column filter, <c>-</c>, <c>^</c>, <c>*</c> or
/// parenthesis from the text means anything to FTS5; the only operators are the <c>OR</c>s and prefix stars put between and after the terms
/// here.</item>
/// </list>
/// </summary>
public static class MemorySearch
{
    /// <summary>The most code points of the turn's text a query is built from.</summary>
    public const int MaxQueryLength = 8000;

    /// <summary>The most terms one query searches for.</summary>
    public const int MaxTerms = 16;

    /// <summary>The fewest code points of a term: shorter words are mostly function words, and trigrams need three.</summary>
    public const int MinTermLength = 3;

    /// <summary>The most code points of a term; a longer "word" is no word anybody searches for.</summary>
    public const int MaxTermLength = 40;

    /// <summary>The fewest code points of a stem searched anywhere in a text: three letters are inside too many words ("alt" in "halten").</summary>
    public const int MinTrigramLength = 4;

    /// <summary>The most stems searched anywhere in a text: the first ones, this round's actions'. A substring search costs most (ADR-0026).</summary>
    public const int MaxTrigramTerms = 8;

    /// <summary>
    /// The search terms of <paramref name="text"/> in the adventure language <paramref name="language"/>: its words, normalized, without stop words
    /// and the words of the <paramref name="players"/>' names, each once (ignoring case), at most <see cref="MaxTerms"/>, in the order they first
    /// appear.
    /// </summary>
    public static IReadOnlyList<string> Terms(string text, string language, IReadOnlyList<string>? players = null)
    {
        var read = string.Concat(StoryNames.Normalize(text).EnumerateRunes().Take(MaxQueryLength).Select(r => r.ToString()));
        // The player characters' names' words count as seen already.
        var seen = new HashSet<string>(Words(string.Join(" ", players ?? [])), StringComparer.OrdinalIgnoreCase);
        return [.. Words(read).Where(w => w.EnumerateRunes().Count() is >= MinTermLength and <= MaxTermLength && w.EnumerateRunes().Any(Rune.IsLetterOrDigit)
            && !CardRules.StopWord(w, language) && seen.Add(w)).Take(MaxTerms)];
    }

    /// <summary>
    /// The stem a term is searched by: a word of 7 code points or more without its last two, of 5 or 6 without its last one, a shorter one whole.
    /// A crude stemmer for English and German endings ("dragons", "Schwertes", "Höhlen"), which ranking by relevance forgives.
    /// </summary>
    public static string Stem(string term)
    {
        var runes = term.EnumerateRunes().ToList();
        var drop = runes.Count >= 7 ? 2 : runes.Count >= 5 ? 1 : 0;
        return string.Concat(runes.Take(runes.Count - drop).Select(r => r.ToString()));
    }

    /// <summary>The query of the words table (<c>memories_fts</c>): any term's stem as a word's prefix; null without terms.</summary>
    public static string? WordQuery(IReadOnlyList<string> terms) =>
        terms.Count == 0 ? null : string.Join(" OR ", Stems(terms).Select(s => Quoted(s) + "*"));

    /// <summary>
    /// The query of the trigram table (<c>memories_trigram</c>): any term's stem of <see cref="MinTrigramLength"/> code points or more anywhere in a
    /// text; null without such.
    /// </summary>
    public static string? TrigramQuery(IReadOnlyList<string> terms) =>
        Stems(terms).Where(s => s.EnumerateRunes().Count() >= MinTrigramLength).Take(MaxTrigramTerms).Select(Quoted).ToList() is { Count: > 0 } stems
            ? string.Join(" OR ", stems)
            : null;

    /// <summary>The words of a text (runs of word characters), normalized.</summary>
    private static IEnumerable<string> Words(string text)
    {
        var normalized = StoryNames.Normalize(text);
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
                yield return normalized[start..at];
                start = -1;
            }
            at += length;
        }
        if (start >= 0)
        {
            yield return normalized[start..];
        }
    }

    /// <summary>The terms' stems, each once (ignoring case).</summary>
    private static IEnumerable<string> Stems(IReadOnlyList<string> terms) => terms.Select(Stem).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>A string for an FTS5 query: in double quotes, any double quote in it doubled, so it is only ever text to search for.</summary>
    public static string Quoted(string text) => string.Create(CultureInfo.InvariantCulture, $"\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");

    /// <summary>Letters, digits and combining marks make up words (as for the alias trigger, <see cref="AliasMatcher"/>).</summary>
    private static bool IsWord(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;
}
