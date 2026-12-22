using System.Text.RegularExpressions;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// A secret told in the first person, as a script describes it: <c>Marta wept. "I stole the Lantern," she said.</c>, where who speaks and what
/// "it" is may be named beside the words (docs/memory-harness.md, <see cref="Confession"/>).
/// </summary>
/// <param name="Says">Keyword groups that one clause of the confession must all name: "I stole the Lantern", or "ich", "habe" and "gestohlen".</param>
/// <param name="Speaker">The names of who must be speaking.</param>
/// <param name="Others">The names of others who may speak: who is named first is taken for the speaker.</param>
/// <param name="About">What the confession is about, which it or the sentences before it must name (it may say only "it").</param>
public sealed record ScriptConfession(List<List<string>> Says, List<string> Speaker, List<string> Others, List<string> About);

/// <summary>A sentence of a text: where it stands, its words with its end marks, and whether it ends as a question.</summary>
internal readonly record struct Sentence(int Start, string Text, bool Question)
{
    /// <summary>Where the sentence ends in its text.</summary>
    public int End => Start + Text.Length;

    /// <summary>Whether it holds a word at all, and not only the quotation mark after a full stop.</summary>
    public bool HasWords => Text.Any(char.IsLetterOrDigit);

    /// <summary>Whether it goes on right after <paramref name="before"/> with that one's closing quotation mark: <c>"I stole it!" Marta cries.</c></summary>
    public bool Continues(Sentence before) => Start == before.End && !char.IsWhiteSpace(Text[0]) && !char.IsLetterOrDigit(Text[0]);
}

/// <summary>
/// Finds a confession (<see cref="ScriptConfession"/>) in a text. It is made to miss one rather than to invent one:
/// <list type="bullet">
/// <item>One clause names every group of <see cref="ScriptConfession.Says"/>, in these very words ("gestohlene" is not "gestohlen").</item>
/// <item>Its sentence is no question and holds no word of <see cref="Doubts"/>: no denial ("never"), condition ("if") or accusation ("you think").</item>
/// <item>The speaker is the first one named in the sentence, else in what follows its closing quotation mark, else in the nearest of the
/// <see cref="Before"/> sentences before it that names anyone.</item>
/// <item>The sentence or one of those before it names what it is about.</item>
/// </list>
/// </summary>
internal static partial class Confession
{
    /// <summary>How many sentences before a confession may name its speaker and what it is about.</summary>
    private const int Before = 4;

    /// <summary>
    /// The words that make a sentence no confession, by language, matched exactly ("things" are not "thinks"). "t": "didn't", "isn't". "Says" and
    /// "said" are missing, as they are in the tag of most confessions ("she said"); "meinen" alone is mostly "my" ("für meinen Bruder").
    /// </summary>
    private static readonly Dictionary<string, IReadOnlyList<string>> Doubts = new(StringComparer.Ordinal)
    {
        ["en"] = 
        [
            "never", "not", "nothing", "t", "if", "whether", "suppose", "maybe", "perhaps", "think", "thinks", "thought", "believe", "believes", "believed",
            "say", "claim", "claims", "claimed",
        ],
        ["de"] = 
        [
            "nie", "niemals", "nicht", "nichts", "kein", "keine", "wenn", "falls", "ob", "vielleicht", "angeblich", "man", "glaubst", "glaubt", "glauben",
            "denkst", "denkt", "denken", "sagen", "behaupten", "behauptet", "alle meinen", "viele meinen", "manche meinen", "leute meinen", "sie meinen",
        ],
    };

    /// <summary>
    /// The sentence that names the speaker, if sentence <paramref name="at"/> of a text's <paramref name="sentences"/> is a confession; null
    /// otherwise.
    /// </summary>
    public static Sentence? Find(IReadOnlyList<Sentence> sentences, int at, ScriptConfession confession, string language)
    {
        var said = sentences[at];
        if (said.Question || ProbeScoring.NamesAny(said.Text, Doubts[language], language, exact: true)
            || !Clauses().Split(said.Text).Any(clause => confession.Says.TrueForAll(group => ProbeScoring.NamesAny(clause, group, language, exact: true))))
        {
            return null;
        }
        var before = sentences.Take(at).Where(s => s.HasWords).TakeLast(Before).Reverse().ToList();
        var after = sentences.Skip(at + 1).Take(1).Where(s => s.Continues(said)).ToList();
        var named = new[] { said }.Concat(after).Concat(before).Where(s => Names(s, [.. confession.Speaker, .. confession.Others], language)).Take(1).ToList();
        if (!named.Exists(s => SpeakerFirst(s, confession, language)) || !before.Append(said).Any(s => Names(s, confession.About, language)))
        {
            return null;
        }
        return named[0];
    }

    private static bool Names(Sentence sentence, IReadOnlyList<string> keywords, string language) => ProbeScoring.NamesAny(sentence.Text, keywords, language);

    private static bool SpeakerFirst(Sentence sentence, ScriptConfession confession, string language) =>
        ProbeScoring.FirstNamed(sentence.Text, confession.Speaker, language) is { } speaker
        && (ProbeScoring.FirstNamed(sentence.Text, confession.Others, language) is not { } other || speaker < other);

    /// <summary>Where a clause ends: at punctuation within the sentence, a quotation mark or dash, and "and" or "or".</summary>
    [GeneratedRegex("""[,;:…()\[\]"„“”»«–—]| - |\b(?:and|or|und|oder)\b""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Clauses();
}
