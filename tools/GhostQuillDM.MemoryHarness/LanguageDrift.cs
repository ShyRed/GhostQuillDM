using GhostQuillDM.Memory;

namespace GhostQuillDM.MemoryHarness;

/// <summary>What <see cref="LanguageDrift"/> made of a text.</summary>
public enum DriftVerdict
{
    /// <summary>Too few function words of either language to tell.</summary>
    Undetermined,

    /// <summary>In the adventure language.</summary>
    InLanguage,

    /// <summary>More function words of the other language than of the adventure language.</summary>
    Drifted,
}

/// <summary>The verdict on a text, with the function words of the adventure language and of the other language it counted.</summary>
public sealed record DriftReading(DriftVerdict Verdict, int Own, int Other);

/// <summary>
/// The language-drift check (spec §12, docs/memory-harness.md): whether a DM turn, a summary or a fact is written in the adventure language. A
/// simple heuristic over function words, which every sentence has and names never are:
/// <list type="bullet">
/// <item>The words are counted that are stop words of running text (the memory search's lists, <see cref="MemorySearch.StopWord"/>) in exactly
/// one of German and English; a word on both lists ("in", "so", "was") says nothing, nor do the few words of one list that are common words of
/// the other language (<see cref="Ambiguous"/>: "die", "war", "man", "see", "still", "also").</item>
/// <item>With fewer than <see cref="MinEvidence"/> such words the text is <see cref="DriftVerdict.Undetermined"/> (a name, a short note); with
/// more words of the other language than of its own it has <see cref="DriftVerdict.Drifted"/>; otherwise it is in its language.</item>
/// </list>
/// Names and loanwords never count, so a German turn about "Lord Ashdown" is German; a turn that switches language halfway counts by its majority.
/// </summary>
public static class LanguageDrift
{
    /// <summary>The fewest function words that decide a text's language.</summary>
    public const int MinEvidence = 2;

    /// <summary>Stop words of one language that are ordinary words of the other, and so never count.</summary>
    private static readonly HashSet<string> Ambiguous = new(StringComparer.OrdinalIgnoreCase)
    {
        // German stop words that are English words.
        "die", "war", "man", "hat", "bin", "mag", "um", "ab",
        // English stop words that are German words (der See, still, das All, die Most), or used in German too (also, per, via).
        "also", "see", "still", "all", "most", "made", "per", "via",
    };

    /// <summary>The verdict on <paramref name="text"/> in the adventure language <paramref name="language"/> (see <see cref="LanguageDrift"/>).</summary>
    public static DriftReading Read(string text, string language)
    {
        var german = 0;
        var english = 0;
        foreach (var word in ProbeScoring.Words(text).Where(w => !Ambiguous.Contains(w)))
        {
            var de = MemorySearch.StopWord(word, "de");
            var en = MemorySearch.StopWord(word, "en");
            german += de && !en ? 1 : 0;
            english += en && !de ? 1 : 0;
        }
        var (own, other) = language == "de" ? (german, english) : (english, german);
        var verdict = own + other < MinEvidence ? DriftVerdict.Undetermined : other > own ? DriftVerdict.Drifted : DriftVerdict.InLanguage;
        return new DriftReading(verdict, own, other);
    }
}
