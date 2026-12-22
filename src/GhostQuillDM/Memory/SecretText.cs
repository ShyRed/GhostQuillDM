using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// How the secret guard (<see cref="SecretGuard"/>) reads a text: its sentences, the words that count, and when two words are the same. Plain rules
/// and short word lists for German and English, no grammar.
/// </summary>
internal static class SecretText
{
    /// <summary>The fewest code points of a word that counts ("spy", "Sohn", "tot").</summary>
    private const int MinLetters = 3;

    /// <summary>
    /// Words that give nothing away besides the function words (<see cref="MemorySearch.StopWord"/>), as secrets and ordinary sentences share them:
    /// numbers, times and directions, that something is secret, hidden, known or old (what or where is the secret), the party, the inn and its keeper, and the
    /// commonest verbs and nouns of any round. Kept short on purpose: a word here can never tell a secret.
    /// </summary>
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "first", "second", "third", "last", "day", "days", "week", "weeks",
        "month", "months", "year", "years", "hour", "hours", "night", "nights", "morning", "evening", "today", "tonight", "time", "long", "ago",
        "beneath", "inside", "outside", "way", "place", "town", "city", "village", "people", "man", "men", "woman", "women", "old", "older", "new",
        "secret", "secrets", "secretly", "hide", "hides", "hid", "hidden", "hiding", "keep", "keeps", "kept", "keeping", "hold", "holds", "held", "holding",
        "know", "knows", "knew", "known", "find", "finds", "found", "lie", "lies", "stands", "stood", "want", "wants", "wanted", "tell", "tells", "told", "ask", "asks",
        "asked", "true", "truth", "party", "group", "adventurers", "inn", "tavern", "innkeeper", "work", "works", "worked", "working", "plan", "plans",
        "help", "helps", "give", "gives", "gave", "put", "use", "uses", "used", "behind", "alone", "together", "unbeknownst",
        "north", "northern", "south", "southern", "east", "eastern", "west", "western",
        "zwei", "drei", "vier", "fünf", "sechs", "sieben", "acht", "neun", "zehn", "erste", "ersten", "zweite", "dritte", "letzte", "letzten", "tag",
        "tage", "tagen", "woche", "wochen", "monat", "monate", "monaten", "jahr", "jahre", "jahren", "stunde", "stunden", "nacht", "nächte",
        "morgen", "abend", "heute", "zeit", "lange", "selbst", "innen", "außen", "unterhalb", "innerhalb", "ort", "weg", "stadt", "dorf", "leute", "mann",
        "männer", "frau", "frauen", "alt", "alte", "alten", "alter", "altes", "neu", "neue", "neuen", "geheim", "geheime", "geheimen", "geheimer", "geheimes",
        "geheimnis", "geheimnisse", "heimlich", "insgeheim", "versteckt", "versteckte", "versteckten", "verstecken", "verbirgt", "verbarg", "verborgen",
        "verborgene", "verborgenen", "behält", "hält", "halten", "hielt", "weiß", "wissen", "wusste", "kennt", "kennen", "findet", "finden", "fand", "gefunden",
        "liegt", "lag", "liegen", "steht", "stand", "stehen", "befindet", "fragt", "fragte", "fragen", "wahr", "wahrheit", "will", "gruppe", "abenteurer",
        "gasthaus", "gasthauses", "wirt", "wirtin", "arbeit", "arbeitet", "arbeiten", "arbeitete", "plan", "plant", "pläne", "hilft", "helfen", "half", "erzählt", "erzählte",
        "allein", "zusammen", "norden", "nördlich", "nördlichen", "süden", "südlich", "südlichen", "osten", "östlich", "östlichen", "westen", "westlich", "westlichen",
    };

    /// <summary>The forms of the verbs secrets are told with that share no beginning, by their base form.</summary>
    private static readonly Dictionary<string, string> Irregular = Forms(
        "steal steals stole stolen stealing stehlen stiehlt stahl stahlen gestohlen gestohlene gestohlenen", "slay slays slew slain", "sell sells sold selling",
        "lying lied", "lügen lügt log logen gelogen belügen belügt belog belogen", "vergraben vergräbt vergrub vergruben", "verraten verrät verriet verrieten", "betrügen betrügt betrog betrogen",
        "töten tötet tötete töteten getötet getötete");

    /// <summary>The beginnings of a German participle with "ge-", also after a separable prefix ("angezündet").</summary>
    private static readonly string[] Participle = ["ge", "ange", "aufge", "ausge", "einge", "abge", "zuge", "mitge", "vorge", "nachge", "wegge", "umge"];

    private static readonly HashSet<string> Party = new(StringComparer.OrdinalIgnoreCase) { "party", "group", "adventurers", "gruppe", "abenteurer" };

    /// <summary>Words by which a text says itself that the characters do not know what it tells.</summary>
    private static readonly HashSet<string> Unnoticed = new(StringComparer.OrdinalIgnoreCase)
    {
        "unaware", "unbeknownst", "unnoticed", "unseen", "unknowingly", "secretly", "ahnungslos", "unbemerkt", "ungesehen", "heimlich", "insgeheim",
    };

    /// <summary>More such words, too common to mark a secret, but not in a sentence that reports what the party did.</summary>
    private static readonly HashSet<string> Without = new(StringComparer.OrdinalIgnoreCase) { "without", "unknown", "ohne", "ahnen", "ahnt", "ahnte", "ahnten" };

    /// <summary>
    /// Words by which a sentence denies, guesses or asks, per adventure language: it tells nothing then (<see cref="Tells"/>). An English "who" is not
    /// among them, as it also tells ("it was Marta who stole it").
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> Untold = new(StringComparer.Ordinal)
    {
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "not", "never", "no", "nobody", "none", "nothing", "neither", "nor", "cannot",
            "whether", "if", "wonder", "wonders", "ask", "asks", "asked",
            "perhaps", "maybe", "might", "could", "would", "unlikely", "suspect", "suspects", "believe", "believes", "doubt", "doubts", "deny", "denies", "denied", "rumour", "rumor",
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "nicht", "nie", "niemals", "kein", "keine", "keinen", "keiner", "keinem", "keines", "niemand", "niemandem", "niemanden", "nichts", "weder",
            "ob", "wer", "frage", "fragt", "fragte", "fragen",
            "vielleicht", "möglicherweise", "vermutlich", "angeblich", "könnte", "könnten", "würde", "würden", "hätte", "hätten", "unwahrscheinlich",
            "vermutet", "glaubt", "glauben", "bezweifelt", "bestreitet", "leugnet", "gerücht", "gerüchte", "gerüchten",
        },
    };

    private static readonly HashSet<string> Pronouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "she", "he", "it", "they", "her", "his", "its", "their", "this", "that", "sie", "er", "es", "ihr", "ihre", "sein", "seine", "das", "dies", "dort",
    };

    private static Dictionary<string, string> Forms(params string[] verbs) =>
        verbs.Select(v => v.Split(' ')).SelectMany(v => v.Select(form => (form, v[0]))).ToDictionary(v => v.form, v => v.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>A text's words that count: three letters or more, no function word and none of the common ones, each once.</summary>
    public static List<string> Words(string text, string language) => [.. Content(text, language).Where(w => !Common.Contains(w))];

    /// <summary>A text's words but the function words, each once.</summary>
    public static List<string> Content(string text, string language) =>
    [
        .. MemorySearch.Words(StoryNames.Normalize(text)).Where(w => w.EnumerateRunes().Count() >= MinLetters && !MemorySearch.StopWord(w, language))
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>
    /// Whether a sentence may report what the party did: it opens with a player character's name (a word of <paramref name="players"/>) or with the
    /// party, function words aside, and does not say that something goes unnoticed.
    /// </summary>
    public static bool OpensWithParty(string sentence, string language, IReadOnlyCollection<string> players, out bool party)
    {
        var words = MemorySearch.Words(StoryNames.Normalize(sentence)).ToList();
        var first = words.Find(w => !MemorySearch.StopWord(w, language));
        party = first is not null && Party.Contains(first);
        return first is not null && (party || players.Any(p => SameWord(p, first))) && !words.Exists(w => Unnoticed.Contains(w) || Without.Contains(w));
    }

    /// <summary>
    /// The names a text writes as such, by their words that count: two words or more in a row, each with a capital ("the Drowned Bell", "Zur Ertrunkenen
    /// Glocke"; German capitalises its nouns, but hardly ever two in a row).
    /// </summary>
    public static IEnumerable<List<string>> ProperNames(string text, string language)
    {
        var run = new List<string>();
        foreach (var part in StoryNames.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(""))
        {
            var counts = part.Length > 0 && char.IsUpper(part[0]) ? Words(part, language) : [];
            run.AddRange(counts);
            // A mark after the word ends the name too.
            if (counts.Count == 0 || !char.IsLetterOrDigit(part[^1]))
            {
                if (run.Count > 1)
                {
                    yield return run;
                }
                run = [];
            }
        }
    }

    /// <summary>Whether a text says itself that it tells what the characters do not know (its words but function words: <see cref="Content"/>).</summary>
    public static bool SaysUnnoticed(IEnumerable<string> content) => content.Any(Unnoticed.Contains);

    /// <summary>Whether a sentence goes on about the one before: it opens with a pronoun.</summary>
    public static bool OpensWithPronoun(string sentence) => MemorySearch.Words(StoryNames.Normalize(sentence)).FirstOrDefault() is { } first && Pronouns.Contains(first);

    /// <summary>
    /// Whether a sentence tells anything at all: not if it asks, also within quotes ("„Hast du sie gestohlen?“, fragt Mira"), denies or guesses.
    /// </summary>
    public static bool Tells(string sentence, string language) =>
        !sentence.Contains('?') && !sentence.Contains("n't", StringComparison.OrdinalIgnoreCase) && !sentence.Contains("n’t", StringComparison.OrdinalIgnoreCase)
        && !MemorySearch.Words(StoryNames.Normalize(sentence)).Any((Untold.GetValueOrDefault(language) ?? Untold["en"]).Contains);

    /// <summary>A text as it is compared word for word: without regard to case, spacing and the mark at its end, except that a question stays one.</summary>
    public static string Verbatim(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', '!', '…', ' ').ToUpperInvariant();

    /// <summary>
    /// The sentences of a text, one that denies, guesses or asks also parted at a colon or semicolon: "the Lantern was never lost: she stole it" denies one
    /// thing and tells another.
    /// </summary>
    public static IEnumerable<string> Statements(string text, string language) =>
        Sentences(text).SelectMany(s => Tells(s, language) ? [s] : s.Split([": ", "; "], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The sentences of a text, each with the space after it: they end at a line break, or at <c>. ! ? …</c> (and closing quotes or brackets) before
    /// a space, but not after a number, a single letter or a capitalised word of two ("the 3. gate", "z. B.", "St. Elmo"), which only makes a sentence
    /// longer.
    /// </summary>
    public static IEnumerable<string> Sentences(string text)
    {
        var start = 0;
        for (var at = 0; at < text.Length; at++)
        {
            var end = at + 1;
            if (text[at] is '.' or '!' or '?' or '…')
            {
                while (end < text.Length && text[end] is '.' or '!' or '?' or '…' or '"' or '\'' or ')' or ']' or '”' or '“' or '’' or '‘' or '»' or '«')
                {
                    end++;
                }
                if (end < text.Length && (!char.IsWhiteSpace(text[end]) || (text[at] == '.' && Abbreviated(text, start, at))))
                {
                    at = end - 1;
                    continue;
                }
            }
            else if (text[at] != '\n')
            {
                continue;
            }
            while (end < text.Length && char.IsWhiteSpace(text[end]))
            {
                end++;
            }
            yield return text[start..end];
            start = end;
            at = end - 1;
        }
        if (start < text.Length)
        {
            yield return text[start..];
        }
    }

    private static bool Abbreviated(string text, int start, int dot)
    {
        var from = dot;
        while (from > start && char.IsLetterOrDigit(text[from - 1]))
        {
            from--;
        }
        return dot - from == 1 || (dot - from == 2 && char.IsUpper(text[from])) || (dot > from && text.AsSpan(from, dot - from).IndexOfAnyExceptInRange('0', '9') < 0);
    }

    /// <summary>
    /// Whether two words are one in another form: the shorter begins the longer with at most three letters more ("steal", "stealing"; a word of three
    /// letters with one, "tot", "tote"), both share a long beginning ("vergiften", "vergiftet"), either after a German "ge-" ("getötet", "tötete"; "angezündet", "anzündete"), or they are
    /// forms of one of a few verbs ("stahl", "gestohlen").
    /// </summary>
    public static bool SameWord(string a, string b) =>
        Irregular.TryGetValue(a, out var baseOfA) && Irregular.TryGetValue(b, out var baseOfB)
            ? baseOfA == baseOfB
            : SameForm(a, b) || SameForm(WithoutGe(a), WithoutGe(b));

    private static string WithoutGe(string word)
    {
        if (word.Length < 6 || !word.Contains("ge", StringComparison.OrdinalIgnoreCase))
        {
            return word;
        }
        return Array.Find(Participle, p => word.StartsWith(p, StringComparison.OrdinalIgnoreCase)) is { } begin ? word.Remove(begin.Length - 2, 2) : word;
    }

    private static bool SameForm(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;
        var common = 0;
        while (common < shorter.Length && char.ToUpperInvariant(shorter[common]) == char.ToUpperInvariant(longer[common]))
        {
            common++;
        }
        var more = longer.Length - common;
        if (common < shorter.Length)
        {
            return common >= 6 && more <= 2;
        }
        return shorter.Length > MinLetters ? more <= 3 : more == 0 || (more == 1 && char.ToLowerInvariant(longer[^1]) is 's' or 'e' or 'n');
    }

    /// <summary>Whether a text that has the word <paramref name="said"/> says <paramref name="word"/>: in any form, or in a compound.</summary>
    public static bool Holds(string said, string word) => SameWord(said, word) || Compound(said, word);

    /// <summary>
    /// Whether one word, of seven letters or more, is part of the other ("Zisterne", "Kelderzisterne"). A text that says either tells of the other, but
    /// that one is public does not make the other so.
    /// </summary>
    public static bool Compound(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 7 && longer.Contains(shorter, StringComparison.OrdinalIgnoreCase);
    }
}
