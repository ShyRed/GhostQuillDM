using System.Runtime.InteropServices;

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
    private readonly Lazy<Dictionary<string, List<int>>> _where;
    private readonly Lazy<Dictionary<string, int>> _sayings;
    private readonly Dictionary<string, List<int>> _holding = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Card, Secret Secret)> _guarded;
    private readonly HashSet<string> _stored;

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
        _where = new(WordsOfPublic);
        _sayings = new(Sayings);
        _said = new(_actions.Select(a => a.Text).Concat(input.Earlier.Where(e => !e.Secret).Select(e => e.Text)).SelectMany(Words), StringComparer.OrdinalIgnoreCase);
        _names = Names(reply);

        var earlier = Stored().ToList();
        _stored = [.. earlier.Select(i => i.Text)];
        List<(string Card, string Text, string Saying, Secret Secret, int? Out)> stored = [.. from item in earlier
                                                                                              let text = Named((item.Card, item.Text)).Text
                                                                                              let saying = Saying(item.Card, item.Text)
                                                                                              let secret = Weigh(text, item.Round)
                                                                                              select (item.Card, text, saying, secret, OutSince(saying, secret))];
        // One marked DM-only again once the older one was out is that secret, not a new one. Among the reply's own items it may be so in other words; a stored
        // one must read the same or add no word to it, as the next secret about the same people shares their names and a word with it too.
        var known = stored.Where(s => s.Out is not null).OrderBy(s => s.Out).DistinctBy(s => s.Saying).ToDictionary(s => s.Saying);
        var fresh = from item in Fresh(reply).Where(f => !Withheld(f.Text))
                    let named = Named(item)
                    let secret = Weigh(named.Text, input.Round)
                    where !ToldBefore(Saying(item.Card, item.Text), input.Round + 1) && !known.Values.Any(k => secret.Repeats(k.Secret))
                    select (item.Card, named.Text, Secret: secret);
        // The stored ones whether the prompt shows them or not (#74): a text is compared by the names and words of each, so it is held to those it is about.
        // Those that read alike are compared once.
        _guarded = [.. fresh.Concat(stored.Where(s => s.Out is null && !known.Values.Any(k => k.Out <= s.Secret.Round && (k.Saying == s.Saying || (s.Secret.Repeats(k.Secret) && s.Secret.Items.All(i => i.Words.Exists(w => k.Secret.All.Any(o => SecretText.Holds(o, w)))))))).Select(s => (s.Card, s.Text, s.Secret)))
            .DistinctBy(s => (s.Card, s.Text, string.Join(' ', s.Secret.Telling.SelectMany(i => i.Words)))).Select(s => (s.Card, s.Secret))];
    }

    public bool HasSecrets => _guarded.Count > 0;

    /// <summary>Whether a text is a secret of an earlier round, word for word.</summary>
    public bool Stores(string text) => _stored.Contains(text);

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

    /// <summary>
    /// The round from which a stored secret is out, null while it is none: the first since its own whose public memory tells it, or this one if its narration
    /// does. Its own, if public memory had said it before (<see cref="ToldBefore"/>). The host's word on a card counts in the secret's own round too: it is
    /// dated with the newest final round.
    /// </summary>
    private int? OutSince(string saying, Secret secret)
    {
        if (ToldBefore(saying, secret.Round))
        {
            return secret.Round;
        }
        var told = Near(secret).Where(t => (t.Text.Round > secret.Round || (t.Text.Host && t.Text.Round == secret.Round)) && secret.ToldBy(t.Sentences))
            .Min(t => (int?)t.Text.Round);
        return told ?? (secret.ToldBy(_narration.Value) ? _input.Round : null);
    }

    /// <summary>
    /// The public texts that may tell a secret, found by an index of their words: those with two of its words or more, one of them needed
    /// (<see cref="Secret.Needed"/>). <see cref="Secret.ToldBy"/> says no to every other one, and in a long adventure that is nearly all.
    /// </summary>
    private IEnumerable<PublicText> Near(Secret secret)
    {
        var needed = secret.Needed.SelectMany(Holding).ToHashSet();
        return secret.All.SelectMany(Holding).CountBy(at => at).Where(t => t.Value > 1 && needed.Contains(t.Key)).Select(t => _public.Value[t.Key]);
    }

    /// <summary>The public texts, by their place in the list, that hold a word in any form.</summary>
    private List<int> Holding(string word)
    {
        if (!_holding.TryGetValue(word, out var texts))
        {
            _holding[word] = texts = [.. _where.Value.Where(w => SecretText.Holds(w.Key, word)).SelectMany(w => w.Value).Distinct()];
        }
        return texts;
    }

    private Dictionary<string, List<int>> WordsOfPublic()
    {
        var index = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (at, text) in _public.Value.Index())
        {
            foreach (var word in text.Sentences.SelectMany(s => s.Words.Concat(s.All)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                (CollectionsMarshal.GetValueRefOrAddDefault(index, word, out _) ??= []).Add(at);
            }
        }
        return index;
    }

    /// <summary>
    /// Whether public memory of the rounds before <paramref name="round"/> said a secret word for word, as a text or a sentence of its own. Not in other words:
    /// those cannot tell who did it from who reports it or suffers it.
    /// </summary>
    private bool ToldBefore(string saying, int round) => _sayings.Value.TryGetValue(saying, out var first) && first < round;

    /// <summary>The public texts and their sentences as they are compared word for word, each with the first round that has it.</summary>
    private Dictionary<string, int> Sayings()
    {
        var sayings = new Dictionary<string, int>();
        foreach (var text in _input.Earlier.Where(e => !e.Secret))
        {
            foreach (var saying in SecretText.Sentences(text.Text).Append(text.Text).Select(SecretText.Verbatim))
            {
                sayings[saying] = Math.Min(text.Round, sayings.GetValueOrDefault(saying, int.MaxValue));
            }
        }
        return sayings;
    }

    /// <summary>
    /// A DM-only text as it is compared word for word. One on a card that does not name it ("Sells relics to the pirates.") is that card's alone: the same words
    /// elsewhere may be about somebody else.
    /// </summary>
    private string Saying(string card, string text) =>
        SecretText.Verbatim(Words(card).Exists(c => Words(text).Exists(w => SecretText.SameWord(w, c))) ? text : Named((card, text)).Text);

    /// <summary>
    /// The reply's own DM-only items, each with its card: facts, notes, retirements, card changes, and the DM-only new cards.
    /// </summary>
    internal static IEnumerable<(string Card, string Text)> Fresh(ArchivistReply reply) =>
        reply.Facts.Where(f => f.Visibility == ArchivistSchema.DmOnly).Select(f => ("", f.Text))
            .Concat(reply.NewCards.Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => (c.Name, c.Description)))
            .Concat(reply.CardUpdates.Where(u => u.Visibility == ArchivistSchema.DmOnly && u.Field is EntityCards.Name or EntityCards.Description or EntityCards.AddAlias)
                .Select(u => (u.Card, u.Value)))
            .Concat(reply.CardNotes.Concat(reply.RetiredCards).Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => (n.Card, n.Note)));

    /// <summary>
    /// Every DM-only item of the earlier rounds, each with its card, if any: the facts, the DM-only cards, and every DM-only note, however old. Not what the
    /// guard withheld.
    /// </summary>
    private IEnumerable<(string Card, string Text, int Round)> Stored() =>
        _input.Earlier.Where(m => m.Secret).Select(m => (Card: "", m.Text, m.Round))
            .Concat(_input.Cards.SelectMany(c => c.Visibility == ArchivistSchema.DmOnly ? [Described(c), .. Noted(c)] : Noted(c)))
            .Where(i => !Withheld(i.Text));

    private static (string Card, string Text, int Round) Described(EntityCard card) => (card.Name, card.Description, card.Round);

    private static IEnumerable<(string Card, string Text, int Round)> Noted(EntityCard card) =>
        card.Notes.Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => (card.Name, n.Text, n.Round));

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
