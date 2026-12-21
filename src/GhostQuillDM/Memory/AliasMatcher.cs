using System.Buffers;
using System.Globalization;
using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// The alias trigger of entity cards (#18, spec §6, ADR-0009, ADR-0023): a card is mentioned in a text where its name or one of its aliases
/// appears as a whole word, compared ordinal ignore-case. #18 uses it to give the Archivist the cards a round involves; #19 puts cards into the
/// DM's prompt with it, on the DM turn's path, so it is one precompiled automaton (ADR-0025).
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
/// <item>Efficient (#19, ADR-0025): every term of every entry goes into one Aho-Corasick automaton over the upper-cased text, built once (the
/// card index keeps it per adventure until its cards change, <see cref="CardIndex"/>), so a text is read once however many cards and aliases
/// there are. Each match the automaton reports is checked again with the ordinal ignore-case comparison and the word boundaries, so it finds
/// exactly what searching each term in turn would.</item>
/// </list>
/// </summary>
public sealed class AliasMatcher
{
    /// <summary>The entries' ids, in the order the matcher was given them.</summary>
    private readonly long[] _ids;

    /// <summary>Every term, normalized, and the entry it belongs to.</summary>
    private readonly string[] _terms;

    private readonly int[] _entryOf;

    /// <summary>The automaton's moves: (state, upper-cased UTF-16 unit) to state; state 0 is the root.</summary>
    private readonly Dictionary<long, int> _moves = [];

    /// <summary>Per state: the longest proper suffix that is also a state (its failure link).</summary>
    private readonly int[] _fail;

    /// <summary>Per state: the terms that end exactly there.</summary>
    private readonly int[][] _ending;

    /// <summary>Per state: the nearest state down its failure links where a term ends, or 0 for none (its output link).</summary>
    private readonly int[] _output;

    /// <summary>A matcher for the given cards (or anything else with an id) and their terms: a name and its aliases.</summary>
    public AliasMatcher(IEnumerable<(long Id, IEnumerable<string> Terms)> entries)
    {
        var ids = new List<long>();
        var terms = new List<string>();
        var entryOf = new List<int>();
        foreach (var (id, entryTerms) in entries)
        {
            foreach (var term in entryTerms.Select(Collapse).Where(t => t.Length > 0))
            {
                terms.Add(term);
                entryOf.Add(ids.Count);
            }
            ids.Add(id);
        }
        _ids = [.. ids];
        _terms = [.. terms];
        _entryOf = [.. entryOf];

        // The trie of the upper-cased terms, with each state's children and the unit that leads to it.
        var ending = new List<List<int>> { new() };
        var children = new List<List<int>> { new() };
        var unit = new List<char> { '\0' };
        for (var t = 0; t < _terms.Length; t++)
        {
            var state = 0;
            foreach (var c in Fold(_terms[t]))
            {
                if (!_moves.TryGetValue(Key(state, c), out var next))
                {
                    next = ending.Count;
                    ending.Add([]);
                    children.Add([]);
                    unit.Add(c);
                    _moves[Key(state, c)] = next;
                    children[state].Add(next);
                }
                state = next;
            }
            ending[state].Add(t);
        }
        _ending = [.. ending.Select(e => e.ToArray())];
        _fail = new int[ending.Count];
        _output = new int[ending.Count];

        // Failure and output links, breadth first, so the links of a state's suffixes are known before its own.
        var queue = new Queue<int>(children[0]);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var child in children[parent])
            {
                if (parent != 0)
                {
                    var fallback = _fail[parent];
                    while (fallback != 0 && !_moves.ContainsKey(Key(fallback, unit[child])))
                    {
                        fallback = _fail[fallback];
                    }
                    _fail[child] = _moves.GetValueOrDefault(Key(fallback, unit[child]));
                }
                _output[child] = _ending[_fail[child]].Length > 0 ? _fail[child] : _output[_fail[child]];
                queue.Enqueue(child);
            }
        }
    }

    /// <summary>How many terms the matcher knows (all entries together).</summary>
    public int TermCount => _terms.Length;

    /// <summary>
    /// The ids whose terms <paramref name="text"/> mentions, each once, in the order of their first mention (ties by the order the matcher was
    /// given them).
    /// </summary>
    public IReadOnlyList<long> Find(string text)
    {
        if (_terms.Length == 0)
        {
            return [];
        }
        var collapsed = Collapse(text);
        var folded = Fold(collapsed);
        var first = new int[_ids.Length];
        Array.Fill(first, int.MaxValue);
        var state = 0;
        for (var i = 0; i < folded.Length; i++)
        {
            var key = folded[i];
            int next;
            while (!_moves.TryGetValue(Key(state, key), out next) && state != 0)
            {
                state = _fail[state];
            }
            state = next;
            for (var at = _ending[state].Length > 0 ? state : _output[state]; at != 0; at = _output[at])
            {
                foreach (var term in _ending[at])
                {
                    var length = _terms[term].Length;
                    var start = i - length + 1;
                    var entry = _entryOf[term];
                    if (start < first[entry]
                        && string.Compare(collapsed, start, _terms[term], 0, length, StringComparison.OrdinalIgnoreCase) == 0
                        && Bounded(collapsed, start, _terms[term]))
                    {
                        first[entry] = start;
                    }
                }
            }
        }
        return [.. Enumerable.Range(0, _ids.Length).Where(e => first[e] != int.MaxValue).OrderBy(e => first[e]).ThenBy(e => e).Select(e => _ids[e])];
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

    private static long Key(int state, char c) => ((long)state << 16) | c;

    /// <summary>
    /// The text upper-cased one UTF-16 unit (or surrogate pair) at a time, keeping its length, so positions stay those of the text: at least as
    /// coarse as the ordinal ignore-case comparison, which then decides each match.
    /// </summary>
    private static string Fold(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            if (char.IsSurrogatePair(source, i))
            {
                var upper = Rune.ToUpperInvariant(new Rune(source[i], source[i + 1]));
                if (upper.Utf16SequenceLength != 2 || !upper.TryEncodeToUtf16(span[i..], out _))
                {
                    span[i] = source[i];
                    span[i + 1] = source[i + 1];
                }
                i++;
                continue;
            }
            span[i] = char.ToUpperInvariant(source[i]);
        }
    });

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
