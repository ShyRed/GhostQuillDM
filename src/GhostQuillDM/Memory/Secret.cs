namespace GhostQuillDM.Memory;

/// <summary>
/// A text as a secret is compared with it: its words that count, all its words but function words (<see cref="All"/>), and those of an action it
/// reports (<see cref="Reported"/>), which tell nothing.
/// </summary>
internal sealed record Passage(IReadOnlyList<string> Words, IReadOnlyList<string> All, IReadOnlyList<string> Reported)
{
    public Passage With(Passage next) => new([.. Words, .. next.Words], [.. All, .. next.All], [.. Reported, .. next.Reported]);
}

/// <summary>One thing a secret says: a word, or a name (all its words in the secret count once).</summary>
internal sealed record SecretItem(List<string> Words, bool IsName, bool Player, bool Place);

/// <summary>
/// A DM-only text as the things it says (<see cref="Items"/>), of which <see cref="Telling"/> were not public when it was written: what tells it. Two
/// questions are asked about a public text, and the first is the wider one:
/// <list type="bullet">
/// <item><see cref="HintedBy"/>, may the text stay public? Not if it holds a telling word and a name of the secret, or, naming none, two telling words
/// that are at least half of them.</item>
/// <item><see cref="ToldBy"/>, is the secret out? Only by a passage of at most two neighbouring sentences with a name and two telling words; the only
/// one it has must stand in one sentence with all its names.</item>
/// </list>
/// Both are answered yes, too, by a sentence that connects two of its names with another word of it, and by one that says nearly the same; and so is
/// the first by one with two of its names, no place's, that says itself that it goes unnoticed ("secretly").
/// </summary>
internal sealed record Secret(int Round, IReadOnlyList<SecretItem> Items, IReadOnlyList<SecretItem> Telling, IReadOnlyList<string> All)
{
    /// <summary>The names it is recognised by: the player characters', who are in every sentence, only when it has no other.</summary>
    private List<SecretItem> Names { get; } = Items.Any(i => i.IsName && !i.Player) ? [.. Items.Where(i => i.IsName && !i.Player)] : [.. Items.Where(i => i.IsName)];

    /// <summary>The words in it that the players had said in its round: they count for <see cref="HintedBy"/>, but tell nothing later.</summary>
    public IReadOnlyList<string> SaidByPlayers { get; init; } = [];

    /// <summary>
    /// Whether <paramref name="text"/> repeats some of it, so it may not be public; <paramref name="scene"/>: words that tell nothing in it, as the
    /// characters are where they name.
    /// </summary>
    public bool HintedBy(Passage text, IReadOnlyList<string> scene)
    {
        var told = Telling.Where(i => Says(text, i) && !Holds(scene, i)).ToList();
        return Names.Exists(n => Holds(text.Words, n) && told.Exists(t => t != n)) || (told.Count > 1 && told.Count * 2 >= Telling.Count) || Connects(text) || SameAs(text)
            || (SecretText.SaysUnnoticed(text.All) && Names.Count(n => !n.Place && Holds(text.Words, n)) > 1);
    }

    /// <summary>Whether one of the <paramref name="sentences"/>, or two in a row, tell it; <paramref name="connected"/>: also by what one connects.</summary>
    public bool ToldBy(IReadOnlyList<Passage> sentences, bool connected = true)
    {
        var telling = Telling.Where(i => !i.Words.Exists(w => SaidByPlayers.Any(s => SecretText.SameWord(s, w)))).ToList();
        bool Tells(Passage passage)
        {
            var told = telling.Where(i => Says(passage, i)).ToList();
            return Names.Count > 0
                ? Names.Exists(n => Holds(passage.Words, n) && told.Count(t => t != n) is var words && (words > 1 || (words == 1 && Alone(n) && Names.TrueForAll(o => Holds(passage.Words, o)))))
                : told.Count > 1 && told.Count * 2 >= telling.Count;
        }
        bool Alone(SecretItem name) => telling.Count(t => t != name) == 1;
        for (var at = 0; at < sentences.Count; at++)
        {
            var sentence = sentences[at];
            if (Tells(sentence) || (connected && Connects(sentence)) || SameAs(sentence)
                || (telling.Count > 1 && at + 1 < sentences.Count && Tells(sentence.With(sentences[at + 1]))))
            {
                return true;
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

    /// <summary>Whether a text holds one of the names it is recognised by.</summary>
    public bool NamedIn(Passage text) => Names.Exists(n => Holds(text.Words, n));

    private bool Connects(Passage sentence) => Named(sentence) > 1 && Items.Any(i => !i.IsName && Says(sentence, i));

    /// <summary>How many of its names a text holds, the player characters' aside.</summary>
    private int Named(Passage text) => Items.Count(i => i.IsName && !i.Player && Holds(text.Words, i));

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

    private static bool Says(Passage text, SecretItem item) => Holds(text.Words, item) && !Holds(text.Reported, item);

    private static bool Holds(IReadOnlyList<string> words, SecretItem item) =>
        item.Words.Exists(w => words.Any(o => SecretText.SameWord(o, w) || SecretText.Compound(o, w)));
}
