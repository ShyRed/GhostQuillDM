namespace GhostQuillDM.Memory;

/// <summary>
/// A text as a secret is compared with it: its words that count, all its words but function words (<see cref="All"/>), and those that tell
/// nothing (<see cref="Idle"/>): of an action it reports, or all of a sentence that denies, guesses or asks.
/// </summary>
internal sealed record Passage(IReadOnlyList<string> Words, IReadOnlyList<string> All, IReadOnlyList<string> Idle)
{
    public Passage With(Passage next) => new([.. Words, .. next.Words], [.. All, .. next.All], [.. Idle, .. next.Idle]);
}

/// <summary>
/// One thing a secret says: a word, or a name (all its words in the secret count once). <see cref="Connects"/>: a name that means something beside
/// another: not a player character's, who is in every sentence, and not a place's, as everything happens somewhere.
/// </summary>
internal sealed record SecretItem(List<string> Words, bool IsName, bool Player, bool Connects)
{
    /// <summary>The names on whose public cards a word stands: it tells nothing beside them, but does beside others ("stolen" is known of the Lantern, not of Marta).</summary>
    public List<SecretItem> KnownOf { get; } = [];
}

/// <summary>
/// A DM-only text as the things it says (<see cref="Items"/>), of which <see cref="Telling"/> were not public when it was written: what tells it. Two
/// questions are asked about a public text, and the first is the wider one:
/// <list type="bullet">
/// <item><see cref="HintedBy"/>, may the text stay public? Not if it holds a telling word and a name of the secret, or, naming none, two telling words
/// that are at least half of them.</item>
/// <item><see cref="ToldBy"/>, is the secret out? Only by a passage of at most two neighbouring sentences with a name and two telling words, or
/// with all its names and the only one it has.</item>
/// </list>
/// Both are answered yes, too, by a sentence that connects two of its names, no place's, with another word of it, and by one that says nearly the same; and so
/// is the first by one with two such names that says itself that it goes unnoticed ("secretly").
/// </summary>
internal sealed record Secret(int Round, IReadOnlyList<SecretItem> Items, IReadOnlyList<SecretItem> Telling, IReadOnlyList<string> All)
{
    /// <summary>The names it is recognised by: the player characters', who are in every sentence, only when it has no other.</summary>
    private List<SecretItem> Names { get; } = Items.Any(i => i.IsName && !i.Player) ? [.. Items.Where(i => i.IsName && !i.Player)] : [.. Items.Where(i => i.IsName)];

    /// <summary>The words of which every text that tells it (<see cref="ToldBy"/>) holds one: those of no public name, or any where it is all names.</summary>
    public IReadOnlyList<string> Needed { get; } = Items.Any(i => !i.IsName) ? [.. Items.Where(i => !i.IsName || Telling.Contains(i)).SelectMany(i => i.Words)] : All;

    /// <summary>What it has to tell: the things not public when it was written, and those public only of one of its names.</summary>
    public IReadOnlyList<SecretItem> Points { get; } = [.. Items.Where(i => Telling.Contains(i) || i.KnownOf.Count > 0)];

    /// <summary>Whether <paramref name="text"/> repeats some of it, so it may not be public.</summary>
    public bool HintedBy(Passage text)
    {
        var told = Items.Where(i => Tells(i, text) && Says(text, i)).ToList();
        return Names.Exists(n => Holds(text.Words, n) && told.Exists(t => t != n)) || (told.Count > 1 && told.Count * 2 >= Telling.Count) || Connects(text) || SameAs(text)
            || (Named(text) > 1 && SecretText.SaysUnnoticed(text.All));
    }

    /// <summary>Whether a passage of the <paramref name="sentences"/> tells it; <paramref name="connected"/>: also by what one sentence connects.</summary>
    public bool ToldBy(IReadOnlyList<Passage> sentences, bool connected = true)
    {
        for (var at = 0; at < sentences.Count; at++)
        {
            var sentence = sentences[at];
            if ((connected && Connects(sentence)) || SameAs(sentence) || Told(sentence) || (at + 1 < sentences.Count && Told(sentence.With(sentences[at + 1]))))
            {
                return true;
            }
        }
        return false;

        bool Told(Passage passage)
        {
            var told = Points.Where(i => Tells(i, passage) && Says(passage, i)).ToList();
            return Names.Count == 0
                ? told.Count > 1 && told.Count * 2 >= Points.Count
                : Names.Exists(n => Holds(passage.Words, n) && (told.Count(t => t != n) > 1 || (Only(n, told) && Names.TrueForAll(o => Holds(passage.Words, o)))));
        }
        // Whether what is told beside a name is the only thing the secret has to tell.
        bool Only(SecretItem name, List<SecretItem> told) => Points.Count(t => t != name) == 1 && told.Exists(t => t != name);
    }

    /// <summary>
    /// Whether <paramref name="texts"/> told it before it was one: those that tell it (<see cref="ToldBy"/>, but not by a mere connection, which two names
    /// meeting by chance make) say together all it has to tell, and one of them names all its people and things (<see cref="Names"/>), which may be public by
    /// themselves. That Corvin waits at the jetty does not tell that he waits there to betray Mira, nor that the Lantern was stolen that Marta did it.
    /// </summary>
    public bool ToldInFullBy(IEnumerable<IReadOnlyList<Passage>> texts)
    {
        var left = Points.ToList();
        var named = false;
        foreach (var text in texts)
        {
            bool Said(SecretItem item) => text.Any(s => Says(s, item));
            var names = !named && Names.TrueForAll(Said);
            // The cheaper questions first: a text that says nothing of what is left need not be read for the rest.
            if ((names || left.Exists(Said)) && ToldBy(text, connected: false))
            {
                left.RemoveAll(Said);
                named |= names;
                if (named && left.Count == 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Whether this secret is <paramref name="earlier"/> told again: they share a name, if it has any, and more than half of the words of the shorter one;
    /// or two names and any word. Another secret about the same person is a new one.
    /// </summary>
    public bool Repeats(Secret earlier)
    {
        var mine = new Passage([.. Items.SelectMany(i => i.Words)], All, []);
        var names = earlier.Names.Count(i => Holds(mine.Words, i));
        var words = earlier.Items.Count(i => !i.IsName && Holds(mine.Words, i));
        if (names > 1 && words > 0)
        {
            return true;
        }
        var most = words * 2 > Math.Min(Items.Count(i => !i.IsName), earlier.Items.Count(i => !i.IsName));
        return (most && (names > 0 || earlier.Names.Count == 0)) || earlier.SameAs(mine);
    }

    /// <summary>Whether a thing it says would tell something in a text: one not public, or public only of a name the text does not hold.</summary>
    private bool Tells(SecretItem item, Passage text) =>
        Telling.Contains(item) || (item.KnownOf.Count > 0 && !item.KnownOf.Exists(n => Holds(text.Words, n)));

    private bool Connects(Passage sentence) => Named(sentence) > 1 && Items.Any(i => !i.IsName && Says(sentence, i));

    /// <summary>How many of its names that connect a text holds.</summary>
    private int Named(Passage text) => Items.Count(i => i.Connects && Holds(text.Words, i));

    /// <summary>Whether a text says nearly the same: all its plain words, and all but every sixth word of the longer one. For secrets of names and common words.</summary>
    private bool SameAs(Passage text)
    {
        if (All.Count < 2 || !Items.Where(i => !i.IsName).All(i => Holds(text.Words, i)))
        {
            return false;
        }
        var shared = All.Count(w => text.All.Any(o => SecretText.SameWord(o, w)));
        return shared * 6 >= 5 * Math.Max(All.Count, text.All.Count);
    }

    private static bool Says(Passage text, SecretItem item) => Holds(text.Words, item) && !Holds(text.Idle, item);

    private static bool Holds(IReadOnlyList<string> words, SecretItem item) =>
        item.Words.Exists(w => words.Any(o => SecretText.Holds(o, w)));
}
