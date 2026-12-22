using System.Globalization;
using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// The full-text queries of the memory retrieval (#20, ADR-0011, ADR-0026), built from what a DM turn is about. Pure: no database. (The search is
/// the part of the retrieval that matches the round's words; CONTEXT.md, "Retrieval".)
/// <list type="bullet">
/// <item>The turn's sources are each of this round's actions, the newest DM turn and the current scene, each normalized as story names are
/// (<see cref="StoryNames.Normalize"/>), as the index is, and read up to <see cref="MaxQueryLength"/> code points.</item>
/// <item>A source's words are runs of letters, digits and combining marks; anything else separates them. A word is a term when it has
/// <see cref="MinTermLength"/> to <see cref="MaxTermLength"/> code points and is no stop word of running text in the adventure language
/// (<see cref="StopWord"/>) nor a word of a player character's name (the player characters are in every round and most memories, so their
/// names tell nothing about what a round is about; a character named "Wolf" makes "wolf" unsearchable, which is accepted). Each source's terms
/// are ranked longest first (longer words are rarer and say more), then by where they appear; the query takes them round-robin, the first of
/// each source, then the second of each, and so on, each term once ignoring case, at most <see cref="MaxTerms"/>: every player's action counts,
/// and the DM turn and the scene too.</item>
/// <item>Each action is also searched for by itself, with up to <see cref="MaxActionTerms"/> terms, for its close matches (#69,
/// <see cref="MemoryScoring.CloseMatches"/>): in the words table, and only when no memory has any of its words, in the trigram table, there with
/// all its stems.</item>
/// <item>A term is searched by its stem (<see cref="Stem"/>): the words table finds words that start with it (a prefix query), the trigram
/// table texts that hold it anywhere (the first <see cref="MaxTrigramTerms"/> stems of <see cref="MinTrigramLength"/> code points or more), so
/// inflected forms ("Drachen" for "Drache", "dragons" for "dragon") and the parts of German compounds ("Höhle" in "Drachenhöhle") are found.
/// Case and diacritics are folded by the tokenizers, on both sides. Scripts written without spaces (Chinese, Japanese) make one long "word" per
/// run and are not searchable: outside v1's languages.</item>
/// <item>Player text never reaches FTS5's query syntax: a term holds word characters only, and goes in as a string in double quotes (any
/// double quote doubled), so no operator (<c>AND</c>, <c>OR</c>, <c>NOT</c>, <c>NEAR</c>), column filter, <c>-</c>, <c>^</c>, <c>*</c> or
/// parenthesis from the text means anything to FTS5; the only operators are the <c>OR</c>s and prefix stars put between and after the terms
/// here.</item>
/// </list>
/// </summary>
public static class MemorySearch
{
    /// <summary>The most code points of one source a query is built from.</summary>
    public const int MaxQueryLength = 8000;

    /// <summary>The most terms one query searches for.</summary>
    public const int MaxTerms = 16;

    /// <summary>
    /// The most terms the search of one action by itself looks for (#69), in either table: enough for every word of an action of a few paragraphs, so a
    /// long one does not lose the few words that ask about something. The words search costs little more for them, and the substring search runs
    /// only when no memory has any of the words (ADR-0026).
    /// </summary>
    public const int MaxActionTerms = 64;

    /// <summary>The fewest code points of a term: shorter words are mostly function words, and trigrams need three.</summary>
    public const int MinTermLength = 3;

    /// <summary>The most code points of a term; a longer "word" is no word anybody searches for.</summary>
    public const int MaxTermLength = 40;

    /// <summary>The fewest code points of a stem searched anywhere in a text: three letters are inside too many words ("alt" in "halten").</summary>
    public const int MinTrigramLength = 4;

    /// <summary>
    /// The most stems of the turn searched anywhere in a text: the first ones of the round-robin. A substring search costs most (ADR-0026).
    /// </summary>
    public const int MaxTrigramTerms = 8;

    /// <summary>
    /// Function words of running text per adventure language, which match most memories and say nothing about a round: articles, pronouns,
    /// prepositions, conjunctions, auxiliaries and the commonest verbs and adverbs. Not #18's list for card names, which keeps words that may name
    /// a thing ("Old", "Mann"). The secret guard reads this list too (<see cref="SecretText"/>, #68): a word added here can no longer tell a secret.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> StopWords = new(StringComparer.Ordinal)
    {
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "but", "nor", "yet", "then", "else", "than", "that", "this", "these", "those", "there", "here", "where", "when", "while",
            "which", "who", "whom", "whose", "what", "why", "how", "are", "was", "were", "been", "being", "has", "have", "had", "having", "does", "did",
            "doing", "done", "will", "would", "shall", "should", "can", "could", "may", "might", "must", "not", "yes", "for", "with", "without",
            "from", "into", "onto", "upon", "out", "off", "over", "under", "about", "above", "below", "after", "before", "again", "around", "through",
            "between", "across", "against", "along", "among", "behind", "beside", "near", "down", "back", "away", "all", "any", "some", "each",
            "every", "both", "either", "neither", "few", "many", "much", "more", "most", "other", "another", "such", "own", "same", "only", "just",
            "also", "very", "too", "even", "still", "ever", "never", "now", "once", "already", "its", "she", "they", "them", "their", "theirs", "his",
            "her", "hers", "him", "our", "ours", "you", "your", "yours", "mine", "myself", "yourself", "himself", "herself", "itself", "ourselves",
            "themselves", "one", "ones", "something", "anything", "nothing", "everything", "someone", "anyone", "everyone", "nobody", "let", "lets",
            "says", "said", "say", "get", "gets", "got", "goes", "went", "gone", "come", "comes", "came", "make", "makes", "made", "take", "takes",
            "took", "see", "sees", "saw", "look", "looks", "looked", "like", "well", "really", "because", "though", "although", "until", "unless",
            "whether", "since", "within", "toward", "towards", "per", "via", "if", "or", "so", "of", "to", "in", "on", "at", "by", "up", "is", "am",
            "be", "do", "it", "he", "we", "us", "me", "my", "no", "an", "a", "i",
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "der", "die", "das", "den", "dem", "des", "ein", "eine", "einer", "einem", "einen", "eines", "kein", "keine", "keiner", "keinem", "keinen",
            "und", "oder", "aber", "doch", "denn", "sondern", "weil", "dass", "daß", "wenn", "als", "wie", "dann", "dort", "hier", "wohin", "woher",
            "was", "wer", "wen", "wem", "wessen", "warum", "wieso", "ist", "sind", "war", "waren", "bin", "bist", "seid", "sein", "gewesen", "wird",
            "werden", "wurde", "wurden", "worden", "hat", "haben", "hatte", "hatten", "habe", "hast", "kann", "können", "konnte", "konnten", "muss",
            "müssen", "musste", "soll", "sollen", "sollte", "will", "wollen", "wollte", "darf", "dürfen", "mag", "möchte", "nicht", "nichts", "nie",
            "noch", "schon", "auch", "nur", "sehr", "mehr", "viel", "viele", "alle", "alles", "jede", "jeder", "jedes", "jeden", "einige", "manche",
            "andere", "anderen", "ich", "sie", "wir", "ihr", "mich", "dich", "sich", "uns", "euch", "mir", "dir", "ihm", "ihn", "ihnen", "mein",
            "meine", "meinen", "meinem", "meiner", "dein", "deine", "seine", "seinen", "seinem", "seiner", "ihre", "ihren", "ihrem", "ihrer", "unser",
            "unsere", "euer", "eure", "dieser", "diese", "dieses", "diesen", "diesem", "jener", "jene", "man", "mit", "von", "vom", "zum", "zur",
            "ins", "ans", "auf", "aus", "bei", "beim", "nach", "über", "unter", "vor", "hinter", "neben", "zwischen", "durch", "für", "gegen", "ohne",
            "bis", "seit", "während", "wegen", "trotz", "hin", "her", "wieder", "immer", "jetzt", "nun", "dabei", "damit", "dazu", "darauf", "daran",
            "darin", "davon", "dafür", "etwas", "jemand", "niemand", "nein", "sagt", "sagte", "geht", "ging", "gibt", "gab", "kommt", "kam", "macht",
            "machte", "sieht", "sah", "lässt", "ließ",
            // As players write them in their actions ("Ich gehe ..."). Not "sage" and "sagen": a "Sage" is a thing to ask about.
            "gehe", "gehen", "komme", "kommen", "gebe", "geben", "mache", "machen", "sehe", "sehen", "nehme", "nehmen", "lasse", "lassen",
            "es", "er", "du", "zu", "im", "in", "an", "am", "um", "ob", "so", "da", "wo", "ja", "ab",
        },
    };

    /// <summary>Whether <paramref name="word"/> is a stop word of running text in the adventure language (English for any other language).</summary>
    public static bool StopWord(string word, string language) => (StopWords.GetValueOrDefault(language) ?? StopWords["en"]).Contains(word);

    /// <summary>The search terms of one text (see <see cref="Terms(IReadOnlyList{string}, string, IReadOnlyList{string}?, int)"/>).</summary>
    public static IReadOnlyList<string> Terms(string text, string language, IReadOnlyList<string>? players = null, int most = MaxTerms) =>
        Terms([text], language, players, most);

    /// <summary>
    /// The search terms of the turn's <paramref name="sources"/> in the adventure language <paramref name="language"/>, round-robin across the sources
    /// (see <see cref="MemorySearch"/>): their words, normalized, without stop words and the words of the <paramref name="players"/>' names, each
    /// source's longest first, each term once (ignoring case), at most <paramref name="most"/>.
    /// </summary>
    public static IReadOnlyList<string> Terms(IReadOnlyList<string> sources, string language, IReadOnlyList<string>? players = null, int most = MaxTerms)
    {
        // The player characters' names' words count as seen already.
        var seen = new HashSet<string>(Words(StoryNames.Normalize(string.Join(" ", players ?? []))), StringComparer.OrdinalIgnoreCase);
        var ranked = sources.Select(source => Words(Read(StoryNames.Normalize(source)))
                .Where(w => w.EnumerateRunes().Count() is >= MinTermLength and <= MaxTermLength && w.EnumerateRunes().Any(Rune.IsLetterOrDigit)
                    && !StopWord(w, language) && !seen.Contains(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((w, at) => (Word: w, At: at))
                .OrderByDescending(w => w.Word.EnumerateRunes().Count()).ThenBy(w => w.At)
                .Select(w => w.Word).ToList())
            .ToList();
        var terms = new List<string>();
        for (var rank = 0; terms.Count < most && ranked.Exists(r => rank < r.Count); rank++)
        {
            // Lazily, so a word an earlier source gave in this round counts as seen.
            foreach (var word in ranked.Where(r => rank < r.Count).Select(r => r[rank]).Where(w => !seen.Contains(w)))
            {
                if (terms.Count >= most)
                {
                    break;
                }
                seen.Add(word);
                terms.Add(word);
            }
        }
        return terms;
    }

    /// <summary>A normalized text up to its first <see cref="MaxQueryLength"/> code points.</summary>
    private static string Read(string text)
    {
        var at = 0;
        for (var n = 0; n < MaxQueryLength && at < text.Length; n++)
        {
            at += char.IsSurrogatePair(text, at) ? 2 : 1;
        }
        return text[..at];
    }

    /// <summary>
    /// The stem a term is searched by: a word of 7 code points or more without its last two, of 5 or 6 without its last one, a shorter one whole.
    /// A crude stemmer for English and German endings ("dragons", "Schwertes", "Höhlen"), which ranking by relevance forgives.
    /// </summary>
    public static string Stem(string term)
    {
        var runes = term.EnumerateRunes().ToList();
        var drop = runes.Count >= 7 ? 2 : runes.Count >= 5 ? 1 : 0;
        return term[..(term.Length - runes.TakeLast(drop).Sum(r => r.Utf16SequenceLength))];
    }

    /// <summary>The query of the words table (<c>memories_fts</c>): any term's stem as a word's prefix; null without terms.</summary>
    public static string? WordQuery(IReadOnlyList<string> terms) =>
        terms.Count == 0 ? null : string.Join(" OR ", Stems(terms).Select(s => Quoted(s) + "*"));

    /// <summary>
    /// The query of the trigram table (<c>memories_trigram</c>): any term's stem of <see cref="MinTrigramLength"/> code points or more anywhere in a
    /// text, the first <paramref name="most"/> of them; null without such.
    /// </summary>
    public static string? TrigramQuery(IReadOnlyList<string> terms, int most = MaxTrigramTerms) =>
        Stems(terms).Where(s => s.EnumerateRunes().Count() >= MinTrigramLength).Take(most).Select(Quoted).ToList() is { Count: > 0 } stems
            ? string.Join(" OR ", stems)
            : null;

    /// <summary>The words (runs of word characters) of a normalized text; also how the memory test harness (#25) splits answers it scores.</summary>
    internal static IEnumerable<string> Words(string normalized)
    {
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
