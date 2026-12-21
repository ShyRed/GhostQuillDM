using System.Buffers;
using System.Globalization;
using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// The alias trigger of entity cards (#18, spec §6, ADR-0009, ADR-0023): a card is mentioned in a text where its name or one of its aliases
/// appears as a whole word, compared ordinal ignore-case. #18 uses it to give the Archivist the cards a round involves; #19 reuses it to put
/// cards into the DM's prompt.
/// <list type="bullet">
/// <item>Ordinal ignore-case folds umlauts and other letters with a simple case mapping ("JÖRG" is "jörg"), also in the invariant globalization
/// mode the server runs in, but it never treats "ß" and "SS" as equal ("Straße" is not "STRASSE"): an alias list should hold both spellings
/// when it matters.</item>
/// <item>A whole word: the letters, digits and combining marks just before and after the match are not part of it, so "Mara" is not found in
/// "Tamara". Anything else bounds a word, punctuation, hyphens and apostrophes included ("Eldmoor-Brücke" and "Jörg's" mention Eldmoor and
/// Jörg). German compounds and inflected forms are words of their own: "Höhle" is not found in "Drachenhöhle", nor "Jörg" in "Jörgs"; such
/// forms belong in the aliases. Good enough for v1 (ADR-0023).</item>
/// <item>The text and the terms are normalized as every story name is (<see cref="StoryNames"/>): NFC, so a decomposed "Jo\u0308rg" is
/// "Jörg"; format characters such as a soft hyphen or a zero-width space are dropped; runs of whitespace count as one space, so a name
/// broken over a line still matches. The capital "ẞ" is not folded to "ß".</item>
/// </list>
/// </summary>
public sealed class AliasMatcher
{
    private readonly List<(long Id, string[] Terms)> _entries;

    /// <summary>A matcher for the given cards (or anything else with an id) and their terms: a name and its aliases.</summary>
    public AliasMatcher(IEnumerable<(long Id, IEnumerable<string> Terms)> entries) =>
        _entries = [.. entries.Select(e => (e.Id, e.Terms.Select(Collapse).Where(t => t.Length > 0).ToArray()))];

    /// <summary>
    /// The ids whose terms <paramref name="text"/> mentions, each once, in the order of their first mention (ties by the order the matcher was
    /// given them).
    /// </summary>
    public IReadOnlyList<long> Find(string text)
    {
        var collapsed = Collapse(text);
        return [.. _entries
            .Select((e, order) => (e.Id, order, At: e.Terms.Select(t => FirstMention(collapsed, t)).Where(at => at >= 0).DefaultIfEmpty(-1).Min()))
            .Where(e => e.At >= 0)
            .OrderBy(e => e.At).ThenBy(e => e.order)
            .Select(e => e.Id)];
    }

    /// <summary>Whether <paramref name="text"/> mentions <paramref name="term"/> as a whole word, ignoring case (ordinal).</summary>
    public static bool Mentions(string text, string term)
    {
        var collapsed = Collapse(term);
        return collapsed.Length > 0 && FirstMention(Collapse(text), collapsed) >= 0;
    }

    /// <summary>
    /// Whether two names are the same name (<see cref="StoryNames.Same"/>, as for characters): how a card is named in an Archivist operation
    /// and how a fact's entity names are linked to cards.
    /// </summary>
    public static bool SameName(string a, string b) => StoryNames.Same(a, b);

    /// <summary>A name as a key for <see cref="StringComparer.OrdinalIgnoreCase"/> that agrees with <see cref="SameName"/>.</summary>
    public static string Key(string name) => Collapse(name);

    /// <summary>Where <paramref name="term"/> first appears in <paramref name="text"/> as a whole word (both collapsed), or -1.</summary>
    private static int FirstMention(string text, string term)
    {
        var from = 0;
        while (from <= text.Length - term.Length)
        {
            var at = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return -1;
            }
            if (Bounded(text, at, term))
            {
                return at;
            }
            from = at + 1;
        }
        return -1;
    }

    /// <summary>
    /// Whether the match of <paramref name="term"/> at <paramref name="at"/> is a whole word: a term that starts (ends) with a word character
    /// must not have one just before (after) it.
    /// </summary>
    private static bool Bounded(string text, int at, string term)
    {
        var end = at + term.Length;
        if (Rune.DecodeFromUtf16(term, out var first, out _) == OperationStatus.Done && IsWord(first) && at > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(0, at), out var before, out _) == OperationStatus.Done
            && IsWord(before))
        {
            return false;
        }
        return !(Rune.DecodeLastFromUtf16(term, out var last, out _) == OperationStatus.Done && IsWord(last) && end < text.Length
            && Rune.DecodeFromUtf16(text.AsSpan(end), out var after, out _) == OperationStatus.Done && IsWord(after));
    }

    /// <summary>Letters, digits and combining marks make up words; everything else bounds them.</summary>
    private static bool IsWord(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    /// <summary>Normalized as every story name is (<see cref="StoryNames.Normalize"/>): NFC, no format characters, single spaces.</summary>
    private static string Collapse(string text) => StoryNames.Normalize(text);
}
