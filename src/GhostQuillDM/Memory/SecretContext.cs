namespace GhostQuillDM.Memory;

/// <summary>
/// What the secret guard compares a reply with (<see cref="SecretGuard"/>): the names of its round, the secrets it must not repeat, and what is public
/// already. Everything comes from the reply, its round's record and earlier rounds, so a rebuild decides as the first pass did.
/// </summary>
internal sealed class SecretContext
{
    /// <summary>A name by its words, the public card it is of, and whether anything public says it; a place's or thing's new name counts only as a whole.</summary>
    private sealed record Name(List<string> Words, bool Player = false, bool Public = true, EntityCard? Card = null, bool Whole = false, bool Place = false);

    /// <summary>A public text of an earlier round, by its sentences.</summary>
    private sealed record PublicText(EarlierText Text, List<Passage> Sentences);

    private readonly ArchivistInput _input;
    private readonly string _language;
    private readonly HashSet<string> _said;
    private readonly List<Name> _names;
    private readonly List<string> _players;
    private readonly List<EarlierAction> _actions;
    private readonly List<string> _published;
    private readonly List<ArchivistNewCard> _newCards;
    private readonly Lazy<List<Passage>> _narration;
    private readonly Lazy<List<PublicText>> _public;
    private readonly List<(string Card, Secret Secret)> _guarded = [];

    public SecretContext(ArchivistReply reply, ArchivistInput input)
    {
        _input = input;
        _language = input.Language;
        _newCards = reply.NewCards;
        _players = [.. input.Characters.Concat(input.NameHolders).SelectMany(Words).Distinct(StringComparer.OrdinalIgnoreCase)];
        _actions = [.. input.EarlierActions, .. input.Actions.Where(a => !a.HoldingBack).Select(a => new EarlierAction(input.Round, a.CharacterName, a.Text))];
        _published = [.. reply.CardUpdates.Where(MakesPublic).Select(u => u.Card)];
        _narration = new(() => Told(input.Narration, input.Round));
        _public = new(() => [.. input.Earlier.Where(e => !e.Secret).Select(e => new PublicText(e, Told(e.Text, e.Round)))]);
        _said = new(_actions.Select(a => a.Text).Concat(input.Earlier.Where(e => !e.Secret).Select(e => e.Text)).SelectMany(Words), StringComparer.OrdinalIgnoreCase);
        _names = Names(reply);

        // A secret of an earlier round is out once a passage told it since; one the reply marks DM-only again is that secret, not a new one.
        var stored = new Lazy<List<Secret>>(() => [.. Stored().Select(s => Weigh(s.Text, s.Round))]);
        foreach (var (card, text) in Fresh(reply).Where(f => !Withheld(f.Text)).Select(Named))
        {
            var secret = Weigh(text, input.Round);
            if (!ToldBefore(secret, connected: false) && !stored.Value.Exists(e => secret.Repeats(e) && Discovered(e)))
            {
                _guarded.Add((card, secret));
            }
        }
        // A text withheld for a secret is none itself, but where the prompt shows it, the model has read that secret.
        var retold = Shown(withheld: true).Select(s => new Passage(Words(s.Text), SecretText.Content(s.Text, _language), [])).ToList();
        if (retold.Count > 0)
        {
            _guarded.AddRange(stored.Value.Where(s => retold.Exists(s.HintedBy) && !Discovered(s)).Select(s => ("", s)));
        }
        foreach (var (card, text, round) in Shown(withheld: false))
        {
            var secret = Weigh(text, round);
            if (!Discovered(secret))
            {
                _guarded.Add((card, secret));
            }
        }
    }

    public bool HasSecrets => _guarded.Count > 0;

    /// <summary>
    /// Whether a text is a DM-only item already, word for word, that is not out: a memory, a card's note, or the description of a DM-only card of an earlier
    /// round (a rebuild may have kept one this round made). The oldest one decides, as the later ones only repeat it.
    /// </summary>
    public bool Stores(string text) => DmOnlyItems(c => c.Round < _input.Round).Where(i => i.Text == text).OrderBy(i => i.Round).Take(1)
        .Any(i => !Discovered(Weigh(Named((i.Card, i.Text)).Text, i.Round)));

    /// <summary>Whether an update makes a card public.</summary>
    public static bool MakesPublic(ArchivistCardUpdate update) =>
        update.Field == EntityCards.Visibility && update.Value == ArchivistSchema.Public && update.Visibility is null or ArchivistSchema.Public;

    /// <summary>
    /// Whether a public text, on the card <paramref name="card"/> if any, repeats a guarded secret; <paramref name="ofOthers"/>: other than what is
    /// DM-only on that card itself.
    /// </summary>
    public bool Repeats(string text, string card = "", bool ofOthers = false)
    {
        var content = SecretText.Content(text, _language);
        if (content.Count == 0)
        {
            return false;
        }
        List<string> words = [.. Words(text), .. CardsNamed(card).SelectMany(c => c.Terms).Append(card).SelectMany(Words)];
        var passage = new Passage(words, content, Reported(text, _input.Round));
        return _guarded.Exists(g => !(ofOthers && StoryNames.Same(g.Card, card)) && g.Secret.HintedBy(passage));
    }

    /// <summary>Whether a card is DM-only and stays so: what is written on it is no public text.</summary>
    public bool Hidden(string card) => !_published.Exists(p => SameCard(p, card))
        && (CardsNamed(card) is { Count: > 0 } named
            ? named.TrueForAll(c => c.Visibility == ArchivistSchema.DmOnly)
            : _newCards.Exists(c => c.Visibility == ArchivistSchema.DmOnly && StoryNames.Same(c.Name, card)));

    public List<EntityCard> CardsNamed(string name) => name.Length == 0 ? [] : [.. _input.Cards.Where(c => c.Terms.Any(t => StoryNames.Same(t, name)))];

    /// <summary>Whether two names stand for one card.</summary>
    public bool SameCard(string a, string b) => StoryNames.Same(a, b) || CardsNamed(a).Intersect(CardsNamed(b)).Any();

    /// <summary>
    /// The names, public ones first: the player characters', the cards', those of earlier memories, and of the reply's own the ones that are plainly
    /// names (a person's or group's new card, "Marta Venn" as an entity). A name is public when a public card, public memory or a player's action says it,
    /// or as a person's or group's new public card or in a public fact of the reply: to name people is not to tell. What the reply calls a place or a
    /// thing is no public name yet, and a single word ("The Cistern") none at all: it would make a secret's own words harmless.
    /// </summary>
    private List<Name> Names(ArchivistReply reply)
    {
        bool Said(List<string> words) => words.TrueForAll(_said.Contains);
        var names = _input.Characters.Concat(_input.NameHolders).Select(p => new Name(Words(p), Player: true)).ToList();
        foreach (var card in _input.Cards)
        {
            var words = Words(string.Join(" ", card.Terms));
            var shown = card.Visibility == ArchivistSchema.Public;
            names.Add(new Name(words, Public: shown || Said(Words(card.Name)), Card: shown ? card : null, Place: card.Kind == EntityCards.Place));
        }
        foreach (var card in reply.NewCards)
        {
            var words = Words(card.Name);
            var person = card.Kind is "npc" or "faction";
            if (person || words.Count > 1)
            {
                names.Add(new Name(words, Public: Said(words) || (person && card.Visibility == ArchivistSchema.Public), Whole: !person, Place: card.Kind == EntityCards.Place));
            }
        }
        foreach (var earlier in _input.Earlier)
        {
            names.AddRange(earlier.Entities.Where(e => !earlier.Secret || Proper(e)).Select(e => new Name(Words(e), Public: !earlier.Secret || Said(Words(e)))));
        }
        foreach (var fact in reply.Facts)
        {
            names.AddRange(fact.Entities.Where(e => Proper(e) && !reply.NewCards.Exists(c => StoryNames.Same(c.Name, e)))
                .Select(e => new Name(Words(e), Public: fact.Visibility == ArchivistSchema.Public || Said(Words(e)))));
        }
        return [.. names.Where(n => n.Words.Count > 0).DistinctBy(n => (string.Join(' ', n.Words).ToUpperInvariant(), n.Public)).OrderByDescending(n => n.Public)];
    }

    /// <summary>Whether an entity is written as a person's name is: two words or more, each with a capital.</summary>
    private static bool Proper(string entity) => MemorySearch.Words(StoryNames.Normalize(entity)).ToList() is { Count: > 1 } words && words.TrueForAll(w => char.IsUpper(w[0]));

    /// <summary>
    /// A DM-only text of round <paramref name="round"/> as the things it says. What tells it are its words, less those public when it was written: on
    /// the public cards it names, and, of an earlier round, in that round's public memories.
    /// </summary>
    private Secret Weigh(string text, int round)
    {
        var words = Words(text);
        var items = new List<SecretItem>();
        var telling = new List<SecretItem>();
        var byName = new Dictionary<Name, SecretItem>();
        bool Fully(Name name) => name.Words.TrueForAll(w => words.Exists(o => SecretText.SameWord(o, w)));
        // A name it says in full goes before one it says a part of, also one only it knows (most are places): "Fog Cult" is the cult, not the fog, "Drowned Bell" one name.
        var written = SecretText.ProperNames(text, _language).Select(run => new Name(run, Public: run.TrueForAll(_said.Contains), Place: true));
        List<Name> names = [.. _names.Where(n => !n.Whole || Fully(n)).Concat(written).OrderByDescending(n => n.Words.Count > 1 && Fully(n))];
        foreach (var word in words)
        {
            var name = names.Find(n => n.Words.Exists(w => SecretText.SameWord(w, word)));
            if (name is not null && byName.TryGetValue(name, out var item))
            {
                item.Words.Add(word);
                continue;
            }
            item = new SecretItem([word], name is not null, name?.Player ?? false, Connects: name is { Player: false, Place: false });
            items.Add(item);
            if (name is not null)
            {
                byName[name] = item;
            }
            if (name is not { Public: true })
            {
                telling.Add(item);
            }
        }
        bool Known(SecretItem item, List<string> known) => !item.IsName && item.Words.Exists(w => known.Exists(k => SecretText.SameWord(k, w)));
        foreach (var (name, item) in byName.Where(n => n.Key.Card is not null))
        {
            List<string> onCard = [.. OnCard(name.Card!).SelectMany(Words)];
            items.FindAll(i => Known(i, onCard)).ForEach(i => i.KnownOf.Add(item));
        }
        List<string> remembered = round < _input.Round ? [.. _input.Earlier.Where(e => !e.Secret && !e.Card && e.Round == round).SelectMany(e => Words(e.Text))] : [];
        return new Secret(round, items, [.. telling.Where(i => i.KnownOf.Count == 0 && !Known(i, remembered))],
            SecretText.Content(text, _language));
    }

    private static IEnumerable<string> OnCard(EntityCard card) => [card.Description, .. card.Notes.Where(n => n.Visibility == ArchivistSchema.Public).Select(n => n.Text)];

    /// <summary>Whether a secret of an earlier round is out: this round's narration tells it, or public memory of a round since.</summary>
    private bool Discovered(Secret secret) => secret.ToldBy(_narration.Value) || ToldBefore(secret, connected: true);

    /// <summary>
    /// Whether public memory tells a secret: of a round after its own, or for a new one of any round before, and then not by a mere connection, which two
    /// names meeting by chance make. The host's word on a card counts in the secret's own round too: it is dated with the newest final round.
    /// </summary>
    private bool ToldBefore(Secret secret, bool connected) =>
        _public.Value.Exists(t => (secret.Round == _input.Round || t.Text.Round > secret.Round || (t.Text.Host && t.Text.Round == secret.Round))
            && secret.ToldBy(t.Sentences, connected));

    /// <summary>
    /// The reply's own DM-only items, each with its card: facts, notes, retirements, card changes, and the DM-only new cards.
    /// </summary>
    internal static IEnumerable<(string Card, string Text)> Fresh(ArchivistReply reply) =>
        reply.Facts.Where(f => f.Visibility == ArchivistSchema.DmOnly).Select(f => ("", f.Text))
            .Concat(reply.NewCards.Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => (c.Name, c.Description)))
            .Concat(reply.CardUpdates.Where(u => u.Visibility == ArchivistSchema.DmOnly && u.Field is EntityCards.Name or EntityCards.Description or EntityCards.AddAlias)
                .Select(u => (u.Card, u.Value)))
            .Concat(reply.CardNotes.Concat(reply.RetiredCards).Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => (n.Card, n.Note)));

    /// <summary>Every DM-only item of the earlier rounds, as a secret is read; those the guard withheld aside.</summary>
    private IEnumerable<(string Text, int Round)> Stored() =>
        DmOnlyItems(_ => true).Where(i => !Withheld(i.Text)).Select(i => (Named((i.Card, i.Text)).Text, i.Round));

    /// <summary>The DM-only memories, the DM-only notes of the cards, and the descriptions of those DM-only cards that are <paramref name="described"/>.</summary>
    private IEnumerable<(string Card, string Text, int Round)> DmOnlyItems(Func<EntityCard, bool> described) =>
        _input.Earlier.Where(m => m.Secret).Select(m => ("", m.Text, m.Round))
            .Concat(_input.Cards.SelectMany(c => c.Visibility == ArchivistSchema.DmOnly && described(c) ? [Described(c), .. Noted(c, c.Notes)] : Noted(c, c.Notes)));

    /// <summary>
    /// The DM-only items of earlier rounds the prompt shows, each with its card: DM-only cards, and the DM-only ones of the notes shown; and the DM-only
    /// cards the reply makes public. Those the guard withheld, or the others.
    /// </summary>
    private IEnumerable<(string Card, string Text, int Round)> Shown(bool withheld)
    {
        var involved = ArchivistPrompts.InvolvedCards(_input);
        return involved.Union(_published.SelectMany(CardsNamed)).Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(Described)
            .Concat(involved.SelectMany(c => Noted(c, c.Notes.TakeLast(ArchivistPrompts.NotesPerCard))))
            .Where(i => Withheld(i.Text) == withheld).Select(i => (i.Card, Named((i.Card, i.Text)).Text, i.Round));
    }

    private static (string Card, string Text, int Round) Described(EntityCard card) => (card.Name, card.Description, card.Round);

    private static IEnumerable<(string Card, string Text, int Round)> Noted(EntityCard card, IEnumerable<CardNote> notes) =>
        notes.Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => (card.Name, n.Text, n.Round));

    /// <summary>An item as a secret is read: with the name of its card, if it has one.</summary>
    private static (string Card, string Text) Named((string Card, string Text) item) => item.Card.Length == 0 ? item : (item.Card, $"{item.Card}: {item.Text}");

    /// <summary>Whether the guard took a text out of public memory in an earlier round: then it is no secret itself, but may say ordinary things beside one.</summary>
    private bool Withheld(string text) => _input.Withheld.Contains(ArchivistRules.Clean(text, multiline: false));

    /// <summary>The sentences of a text of round <paramref name="round"/>; those that deny, guess or ask name people, but tell nothing.</summary>
    private List<Passage> Told(string text, int round) =>
    [
        .. SecretText.Statements(text, _language).Select(s => (Sentence: s, Words: Words(s), Tells: SecretText.Tells(s, _language)))
            .Select(s => new Passage(s.Words, s.Tells ? SecretText.Content(s.Sentence, _language) : [], s.Tells ? Reported(s.Sentence, round) : s.Words)),
    ];

    /// <summary>The words of the actions a sentence reports: of the player characters it names, when it opens with one, or of all when it opens with the party.</summary>
    private List<string> Reported(string sentence, int round)
    {
        if (!SecretText.OpensWithParty(sentence, _language, _players, out var party))
        {
            return [];
        }
        var words = Words(sentence);
        return [.. _actions.Where(a => a.Round == round && (party || Words(a.Character).Exists(c => words.Exists(w => SecretText.SameWord(w, c))))).SelectMany(a => Words(a.Text))];
    }

    private List<string> Words(string text) => SecretText.Words(text, _language);
}
