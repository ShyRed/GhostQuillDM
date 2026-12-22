using System.Text;

namespace GhostQuillDM.Memory;

/// <summary>
/// A text of an earlier round as the secret guard reads it: a memory, DM-only (<see cref="Secret"/>) or public, with the names it concerns, or a
/// description a public card was given in that round (<see cref="Card"/>).
/// </summary>
public sealed record EarlierText(int Round, string Text, bool Secret, IReadOnlyList<string> Entities, bool Card = false);

/// <summary>
/// Keeps the Archivist's secrets out of public memory (#68, spec §6, ADR-0023). A small model marks a secret <c>dm_only</c> and tells it in the round
/// summary, or in a public card's description, of the same reply; the server compares its public texts with its DM-only ones before the reply is
/// validated and turns what repeats a secret into DM-only memory:
/// <list type="bullet">
/// <item><b>A secret's distinctive words</b> are its words of four letters or more, without function words, number and time words, and every word
/// that is public anyway: the names of public cards, characters and public facts, what the players' actions of the round say, and the public text of the cards
/// the round involves or the reply is about. "Marta Venn stole the Lantern and hides it in the cistern" is left with "stole", "hides" and "cistern". Words count as the
/// same in inflected forms ("stole", "stolen") and as part of a compound ("Zisterne", "Kelderzisterne"), but not in other forms ("stahl",
/// "gestohlen") or as synonyms.</item>
/// <item><b>A public text repeats a secret</b> when it holds one of the secret's distinctive words and one of its names, or, naming none, two
/// distinctive words that are at least half of them. It does so too when it connects what the secret connects: two of its names (not the player
/// characters') and any other word of it, public or not, unless an earlier public sentence or one of the round's actions connects them already.
/// That the Lantern was stolen is public, that Marta Venn stole it is not. So a sentence that merely names the same people stays, and one like "Marta hides her
/// surprise" is withheld: the guard errs toward withholding.</item>
/// <item><b>What is guarded</b>: the reply's own DM-only items, and those of earlier rounds the prompt showed the Archivist (the DM-only cards and
/// notes of the involved cards).</item>
/// <item><b>Discovery</b>: a secret known since an earlier round is no longer guarded, however often the Archivist marks it DM-only again, once the
/// round's actions or narration touch on it (the same test, over the whole record), or once public memory of a round after it tells it; its
/// distinctive words are then those not public when it was written. A secret new in this round is always guarded, also where the narration states it: an aside the characters do not witness reads the same. The rule cannot
/// tell a later aside about an old secret from its discovery, and takes both for discovery.</item>
/// </list>
/// Deterministic, and derived from rounds before the reply's own only, so a rebuild decides as the first pass did.
/// </summary>
public static class SecretGuard
{
    /// <summary>The fewest code points of a word that counts.</summary>
    private const int MinLetters = 4;

    /// <summary>
    /// Words that give nothing away besides the function words (<see cref="MemorySearch.StopWord"/>): numbers and times ("three years ago"), and the
    /// commonest words for having, knowing and hiding, which secrets and ordinary sentences share: that something is hidden is no secret, where is.
    /// </summary>
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "three", "four", "five", "seven", "eight", "nine", "first", "second", "third", "last", "days", "week", "weeks", "month", "months", "year",
        "years", "hour", "hours", "night", "nights", "morning", "evening", "today", "tonight", "time", "long", "beneath", "inside", "outside",
        "hide", "hides", "hidden", "hiding", "keep", "keeps", "kept", "keeping", "hold", "holds", "held", "holding", "know", "knows", "knew", "known",
        "find", "finds", "found", "lies", "stands", "wants", "tells", "told", "asks", "asked", "true", "truth", "people",
        "zwei", "drei", "vier", "fünf", "sechs", "sieben", "acht", "neun", "zehn", "erste", "ersten", "zweite", "dritte", "letzte", "letzten",
        "tage", "tagen", "woche", "wochen", "monat", "monate", "monaten", "jahr", "jahre", "jahren", "stunde", "stunden", "nacht", "nächte",
        "morgen", "abend", "heute", "zeit", "lange", "selbst", "innen", "außen", "unterhalb", "innerhalb",
        "versteckt", "versteckte", "versteckten", "verstecken", "verbirgt", "verborgen", "verborgene", "behält", "hält", "halten", "hielt", "weiß",
        "wissen", "wusste", "kennt", "kennen", "findet", "finden", "fand", "gefunden", "liegt", "lag", "steht", "stand", "befindet", "fragt", "fragte",
        "wahr", "wahrheit", "leute",
    };

    /// <summary>A name the round knows, by its words, and whether it is a player character's: those are in every sentence, so they tell little.</summary>
    private sealed record Name(IReadOnlyList<string> Words, bool Player);

    /// <summary>One thing a secret says: a plain word, or a name (all its words in the secret count once).</summary>
    private sealed record Item(List<string> Words, bool IsName, bool Player);

    /// <summary>A DM-only text and the round it is from, as the things it says; <see cref="Distinctive"/> are those not public anyway.</summary>
    private sealed record Secret(int Round, IReadOnlyList<Item> Items, IReadOnlyList<Item> Distinctive)
    {
        /// <summary>Whether what it connects (<see cref="Connects"/>) is no secret.</summary>
        public bool ConnectionPublic { get; init; }

        /// <summary>Whether it holds anything that is not public.</summary>
        public bool Tells => Distinctive.Count > 0 || (!ConnectionPublic && Connects([.. Items.SelectMany(i => i.Words)]));

        /// <summary>The names a repeating text is recognised by: the player characters' only when the secret has no other.</summary>
        public IReadOnlyList<Item> Names { get; } = Items.Any(i => i.IsName && !i.Player) ? [.. Items.Where(i => i.IsName && !i.Player)] : [.. Items.Where(i => i.IsName)];

        /// <summary>The distinctive things and the names <paramref name="words"/> share with it.</summary>
        public (List<Item> Distinctive, List<Item> Names) Shared(IReadOnlyCollection<string> words) =>
            ([.. Distinctive.Where(i => Holds(words, i))], [.. Names.Where(i => Holds(words, i))]);

        /// <summary>Whether a sentence with these words holds two of its names, player characters' aside, and another word of it.</summary>
        public bool Connects(IReadOnlyCollection<string> words) =>
            Items.Count(i => i.IsName && !i.Player && Holds(words, i)) > 1 && Items.Any(i => !i.IsName && Holds(words, i));

        /// <summary>Whether a sentence with these words repeats it, by its distinctive words or by what it connects (see <see cref="SecretGuard"/>).</summary>
        public bool ToldBySentence(IReadOnlyCollection<string> words) => ToldBy(words) || (!ConnectionPublic && Connects(words));

        /// <summary>Whether a text with these words, of any length, repeats it by its distinctive words.</summary>
        public bool ToldBy(IReadOnlyCollection<string> words)
        {
            var (distinctive, names) = Shared(words);
            if (distinctive.Count == 0)
            {
                return false;
            }
            // A name nothing public holds is distinctive itself; it does not count as the name beside it too.
            var besideAName = names.Exists(n => distinctive.Count > 1 || !distinctive.Contains(n));
            var mostOfIt = distinctive.Count > 1 && distinctive.Count * 2 >= Distinctive.Count;
            return besideAName || mostOfIt;
        }

        /// <summary>
        /// Whether this secret is <paramref name="earlier"/> told again: they share a distinctive word and two names, or more than half of the
        /// distinctive words of the shorter one (and a name, if it has any), or they connect the same. Another secret about the same person is a new one.
        /// </summary>
        public bool Repeats(Secret earlier)
        {
            List<string> words = [.. Items.SelectMany(i => i.Words)];
            var (distinctive, names) = earlier.Shared(words);
            if (distinctive.Count == 0)
            {
                return earlier.Connects(words);
            }
            var mostOfTheShorter = distinctive.Count * 2 > Math.Min(Distinctive.Count, earlier.Distinctive.Count);
            var aNameIfAny = names.Count > 0 || earlier.Names.Count == 0;
            return names.Count > 1 || (mostOfTheShorter && aNameIfAny) || earlier.Connects(words);
        }

        private static bool Holds(IReadOnlyCollection<string> words, Item item) => item.Words.Exists(w => words.Any(o => SameWord(o, w) || Compound(o, w)));
    }

    /// <summary>
    /// The reply with every public text that repeats a secret withheld, and a code per text withheld (<see cref="ArchivistDrops"/>):
    /// the offending sentences leave the round summary, with a sentence right after one that names nobody, as it goes on about it; a public fact, card
    /// note or retirement becomes DM-only; a card update becomes a DM-only one, and a new card's description and aliases become DM-only updates of
    /// it, which leave the card's public fields as they are and keep the text as a DM-only note (<see cref="CardRules"/>).
    /// </summary>
    public static (ArchivistReply Reply, IReadOnlyList<string> Withheld) Apply(ArchivistReply reply, ArchivistInput input)
    {
        var context = new Context(reply, input);
        if (context.Guarded.Count == 0)
        {
            return (reply, []);
        }
        var withheld = new List<string>();
        bool Told(string code, string text, string card = "")
        {
            if (!context.Told(text, card))
            {
                return false;
            }
            withheld.Add(code);
            return true;
        }
        var summary = Summary(reply.RoundSummary, context);
        if (summary != reply.RoundSummary)
        {
            withheld.Add(ArchivistDrops.SummarySecret);
        }
        List<ArchivistFact> facts = [.. reply.Facts.Select(f =>
            f.Visibility == ArchivistSchema.Public && Told(ArchivistDrops.FactSecret, f.Text) ? f with { Visibility = ArchivistSchema.DmOnly } : f)];
        List<ArchivistCardUpdate> updates = [.. reply.CardUpdates.Select(u =>
            u.Visibility is null or ArchivistSchema.Public && u.Field is EntityCards.Name or EntityCards.Description or EntityCards.AddAlias
                && !context.Hidden(u.Card) && Told(ArchivistDrops.CardSecret, u.Value, u.Card)
                ? u with { Visibility = ArchivistSchema.DmOnly }
                : u)];
        var cards = new List<ArchivistNewCard>();
        foreach (var card in reply.NewCards)
        {
            var kept = card;
            if (card.Visibility == ArchivistSchema.Public)
            {
                foreach (var alias in card.Aliases.Where(a => Told(ArchivistDrops.CardSecret, a, card.Name)).ToList())
                {
                    kept = kept with { Aliases = [.. kept.Aliases.Where(a => a != alias)] };
                    updates.Add(new ArchivistCardUpdate(card.Name, EntityCards.AddAlias, alias, ArchivistSchema.DmOnly));
                }
                if (Told(ArchivistDrops.CardSecret, card.Description, card.Name))
                {
                    kept = kept with { Description = "" };
                    updates.Add(new ArchivistCardUpdate(card.Name, EntityCards.Description, card.Description, ArchivistSchema.DmOnly));
                }
            }
            cards.Add(kept);
        }
        List<ArchivistCardNote> Notes(List<ArchivistCardNote> notes) => [.. notes.Select(n =>
            n.Visibility == ArchivistSchema.Public && !context.Hidden(n.Card) && Told(ArchivistDrops.CardSecret, n.Note, n.Card)
                ? n with { Visibility = ArchivistSchema.DmOnly }
                : n)];
        return (reply with
        {
            RoundSummary = summary, Facts = facts, NewCards = cards, CardUpdates = updates, CardNotes = Notes(reply.CardNotes),
            RetiredCards = Notes(reply.RetiredCards),
        }, withheld);
    }

    /// <summary>The summary without the sentences that repeat a secret, and without those that go on about one naming nobody.</summary>
    private static string Summary(string summary, Context context)
    {
        var kept = new StringBuilder();
        var after = false;
        foreach (var sentence in Sentences(summary))
        {
            after = context.Told(sentence) || (after && !context.NamesAnyone(sentence));
            if (!after)
            {
                kept.Append(sentence);
            }
        }
        return kept.Length == summary.Length ? summary : kept.ToString().Trim();
    }

    /// <summary>
    /// The sentences of a text, each with the space after it: they end at a line break, or at <c>. ! ? …</c> (and closing quotes or brackets) before
    /// a space, but not after a number, a single letter or a capitalised word of two ("the 3. gate", "z. B.", "St. Elmo"), which only makes a sentence
    /// longer.
    /// </summary>
    internal static IEnumerable<string> Sentences(string text)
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
    /// Whether two words are one in another form: the shorter begins the longer with at most three letters more ("stole", "stolen"), or both share a
    /// long beginning ("versteckt", "verstecken").
    /// </summary>
    internal static bool SameWord(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        var common = 0;
        while (common < shorter.Length && char.ToUpperInvariant(shorter[common]) == char.ToUpperInvariant(longer[common]))
        {
            common++;
        }
        return (common == shorter.Length && longer.Length - common <= 3)
            || (common >= 6 && longer.Length - common <= 2);
    }

    /// <summary>
    /// Whether one word, of seven letters or more, is part of the other ("Zisterne", "Kelderzisterne"). A text that says either tells of the other, but
    /// that one is public does not make the other so.
    /// </summary>
    internal static bool Compound(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 7 && longer.Contains(shorter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What a reply is compared against: the names and public words of its round, and the secrets guarded in it.</summary>
    private sealed class Context
    {
        private readonly string _language;
        private readonly ArchivistInput _input;
        private readonly List<Name> _names = [];
        private readonly List<ArchivistCardUpdate> _updates;
        private readonly HashSet<string> _publicNames;
        private readonly List<string> _record;
        private readonly List<List<string>> _recordSentences;
        private readonly List<List<string>> _said;
        private readonly Lazy<List<(int Round, List<string> Words)>> _told;
        private readonly Dictionary<int, HashSet<string>> _knownIn = [];

        public Context(ArchivistReply reply, ArchivistInput input)
        {
            _language = input.Language;
            _input = input;
            var publicCards = input.Cards.Where(c => c.Visibility == ArchivistSchema.Public).ToList();
            var involved = ArchivistPrompts.InvolvedCards(input);
            var newCards = reply.NewCards.Where(c => c.Visibility == ArchivistSchema.Public).ToList();
            List<string> players = [.. input.Characters, .. input.NameHolders];
            var publicFacts = reply.Facts.Where(f => f.Visibility == ArchivistSchema.Public).SelectMany(f => f.Entities).ToList();

            foreach (var player in players)
            {
                _names.Add(new Name(Words(player), true));
            }
            foreach (var card in input.Cards)
            {
                _names.Add(new Name(Words(string.Join(" ", card.Terms)), false));
            }
            foreach (var name in reply.NewCards.Select(c => c.Name).Concat(reply.Facts.SelectMany(f => f.Entities))
                .Concat(input.Earlier.SelectMany(m => m.Entities)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                _names.Add(new Name(Words(name), false));
            }

            // What the public knows as the reply is written: names, the public text of the cards the round or the reply is about, and what its actions say.
            HashSet<string> names = new(players.Concat(publicCards.SelectMany(c => c.Terms)).Concat(newCards.Select(c => c.Name))
                .Concat(input.Earlier.Where(m => !m.Secret).SelectMany(m => m.Entities)).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(Words),
                StringComparer.OrdinalIgnoreCase);
            var actions = input.Actions.Where(a => !a.HoldingBack).Select(a => a.Text).ToList();
            List<string> about = [.. reply.Facts.SelectMany(f => f.Entities), .. reply.CardUpdates.Select(u => u.Card),
                .. reply.CardNotes.Concat(reply.RetiredCards).Select(n => n.Card)];
            HashSet<string> known = new(names, StringComparer.OrdinalIgnoreCase);
            known.UnionWith(publicCards.Where(c => involved.Contains(c) || about.Exists(n => Answers(c, n))).SelectMany(PublicText)
                .Concat(publicFacts).Concat(actions).SelectMany(Words));

            List<(string Text, int Round)> stored =
            [
                .. input.Earlier.Where(m => m.Secret).Select(m => (m.Text, m.Round)),
                .. input.Cards.SelectMany(c => c.Notes.Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => (Of(c, n.Text), n.Round))),
                .. input.Cards.Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => (Of(c, c.Description), c.Round)),
            ];
            _told = new(() => [.. input.Earlier.Where(m => !m.Secret).Select(m => (m.Round, m.Text))
                .Concat(publicCards.SelectMany(c => c.Notes.Where(n => n.Visibility == ArchivistSchema.Public).Select(n => (n.Round, n.Text))))
                .SelectMany(m => Sentences(m.Text).Select(s => (m.Round, Words(s))))]);
            var record = string.Join("\n", actions.Append(input.Narration));
            _record = Words(record);
            _recordSentences = [.. Sentences(record).Select(Words)];
            _said = [.. actions.SelectMany(Sentences).Select(Words)];
            _publicNames = names;
            bool Free((string Text, int Round) secret)
            {
                var weighed = Weigh(secret.Text, secret.Round, names);
                return stored.Exists(e => weighed.Repeats(Weigh(e.Text, e.Round, names)) && Discovered(e));
            }
            Guarded = [.. Fresh(reply).Where(s => !Free(s)).Concat(Shown(involved).Where(s => !Discovered(s)))
                .Select(s => Weigh(s.Text, s.Round, known)).Where(s => s.Tells)];
            _updates = reply.CardUpdates;
        }

        /// <summary>
        /// Whether a secret of an earlier round is out: nothing in it was secret then, this round's record touches on it, or public memory of a later
        /// round tells it.
        /// </summary>
        private bool Discovered((string Text, int Round) secret)
        {
            var weighed = Weigh(secret.Text, secret.Round, KnownIn(secret.Round));
            return !weighed.Tells || weighed.ToldBy(_record) || _recordSentences.Exists(weighed.ToldBySentence)
                || _told.Value.Exists(t => t.Round > secret.Round && weighed.ToldBySentence(t.Words));
        }

        /// <summary>
        /// The words that were public when a secret of round <paramref name="round"/> was written: the names, that round's public memories and the
        /// public cards' descriptions up to it.
        /// </summary>
        private HashSet<string> KnownIn(int round)
        {
            if (!_knownIn.TryGetValue(round, out var known))
            {
                known = new HashSet<string>(_publicNames, StringComparer.OrdinalIgnoreCase);
                known.UnionWith(_input.Earlier.Where(m => !m.Secret && (m.Round == round || (m.Card && m.Round < round))).SelectMany(m => Words(m.Text)));
                _knownIn[round] = known;
            }
            return known;
        }

        /// <summary>The secrets the reply's public text must not repeat.</summary>
        public IReadOnlyList<Secret> Guarded { get; }

        /// <summary>Whether a public text, about the card named <paramref name="card"/> if any, repeats a guarded secret.</summary>
        public bool Told(string text, string card = "")
        {
            var words = Words(text);
            if (words.Count == 0)
            {
                return false;
            }
            words.AddRange(Named(card).SelectMany(c => c.Terms).Append(card).SelectMany(Words));
            return Guarded.Any(s => s.ToldBySentence(words));
        }

        /// <summary>Whether a sentence holds a word of any name the round knows.</summary>
        public bool NamesAnyone(string sentence) => Words(sentence).Exists(w => _names.Exists(n => n.Words.Any(o => SameWord(o, w))));

        /// <summary>Whether a card is DM-only and stays so: what is written on it is no public text.</summary>
        public bool Hidden(string card) => Named(card) is { Count: > 0 } named && named.TrueForAll(c => c.Visibility == ArchivistSchema.DmOnly)
            && !_updates.Exists(u => u.Field == EntityCards.Visibility && u.Value == ArchivistSchema.Public && named.Exists(c => Answers(c, u.Card)));

        private List<EntityCard> Named(string card) => card.Length == 0 ? [] : [.. _input.Cards.Where(c => Answers(c, card))];

        private static bool Answers(EntityCard card, string name) => card.Terms.Any(t => StoryNames.Same(t, name));

        /// <summary>The reply's own DM-only items, each with the card it is about.</summary>
        private IEnumerable<(string Text, int Round)> Fresh(ArchivistReply reply) =>
            reply.Facts.Where(f => f.Visibility == ArchivistSchema.DmOnly).Select(f => f.Text)
                .Concat(reply.NewCards.Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => $"{c.Name}: {c.Description}"))
                .Concat(reply.CardUpdates.Where(u => u.Visibility == ArchivistSchema.DmOnly && u.Field is EntityCards.Name or EntityCards.Description or EntityCards.AddAlias)
                    .Select(u => $"{u.Card}: {u.Value}"))
                .Concat(reply.CardNotes.Concat(reply.RetiredCards).Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => $"{n.Card}: {n.Note}"))
                .Select(t => (t, _input.Round));

        /// <summary>The DM-only items of earlier rounds the prompt shows: DM-only cards, and the DM-only ones of the notes shown.</summary>
        private static IEnumerable<(string Text, int Round)> Shown(IReadOnlyList<EntityCard> involved) =>
            involved.Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => (Of(c, c.Description), c.Round))
                .Concat(involved.SelectMany(c => c.Notes.TakeLast(ArchivistPrompts.NotesPerCard).Where(n => n.Visibility == ArchivistSchema.DmOnly)
                    .Select(n => (Of(c, n.Text), n.Round))));

        private static string Of(EntityCard card, string text) => $"{card.Name}: {text}";

        private static IEnumerable<string> PublicText(EntityCard card) =>
            [card.Description, .. card.Notes.Where(n => n.Visibility == ArchivistSchema.Public).Select(n => n.Text)];

        /// <summary>A DM-only text as the things it says, the distinctive ones being those not in <paramref name="known"/>.</summary>
        private Secret Weigh(string text, int round, HashSet<string> known)
        {
            var items = new List<Item>();
            var byName = new Dictionary<int, Item>();
            foreach (var word in Words(text))
            {
                var name = _names.FindIndex(n => n.Words.Any(w => SameWord(w, word)));
                if (name < 0)
                {
                    items.Add(new Item([word], false, false));
                }
                else if (byName.TryGetValue(name, out var item))
                {
                    item.Words.Add(word);
                }
                else
                {
                    byName[name] = item = new Item([word], true, _names[name].Player);
                    items.Add(item);
                }
            }
            var secret = new Secret(round, items, [.. items.Where(i => !i.Words.Exists(w => known.Any(k => SameWord(k, w))))]);
            return secret with { ConnectionPublic = _said.Exists(secret.Connects) || _told.Value.Exists(t => secret.Connects(t.Words)) };
        }

        /// <summary>A text's words that count: four letters or more, no function, number or time word, each once.</summary>
        private List<string> Words(string text) =>
        [
            .. MemorySearch.Words(StoryNames.Normalize(text))
                .Where(w => w.EnumerateRunes().Count() >= MinLetters && !Common.Contains(w) && !MemorySearch.StopWord(w, _language))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
    }
}
