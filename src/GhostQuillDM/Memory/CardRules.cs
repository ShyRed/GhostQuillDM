using System.Text;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>The card an operation changes: an existing card (<see cref="Id"/>), or the <see cref="New"/>th card the same result creates.</summary>
public sealed record CardTarget(long? Id, int? New);

/// <summary>One value a valid card operation writes: the field and its new value (aliases: the whole list, one per line).</summary>
public sealed record CardFieldValue(string Field, string Value);

/// <summary>
/// A validated card operation (#18): <see cref="Op"/> is <c>create</c>, <c>update</c>, <c>note</c> or <c>retire</c>; it writes
/// <see cref="Values"/> to its card and, for a note or a retirement, the note <see cref="Note"/> with <see cref="NoteVisibility"/>.
/// </summary>
public sealed record ValidCardChange(string Op, CardTarget Card, IReadOnlyList<CardFieldValue> Values, string? Note = null, string? NoteVisibility = null);

/// <summary>The valid card operations of a reply, in the order they apply, and the codes of those dropped.</summary>
public sealed record CardChanges(IReadOnlyList<ValidCardChange> Valid, IReadOnlyList<string> Dropped)
{
    public static readonly CardChanges None = new([], []);
}

/// <summary>
/// The card operations of an Archivist reply as it gave them, kept so they can be checked again against the cards when stored; <see cref="Kept"/> are
/// the updates the secret guard adds for card texts it withheld (<see cref="SecretGuard"/>), applied after the reply's own and beside their limit.
/// </summary>
public sealed record CardRequest(List<ArchivistNewCard> NewCards, List<ArchivistCardUpdate> Updates, List<ArchivistCardNote> Notes,
    List<ArchivistCardNote> Retired)
{
    public static readonly CardRequest None = new([], [], [], []);

    public List<ArchivistCardUpdate> Kept { get; init; } = [];
}

/// <summary>A name or alias the host gave a card (#22): it is taken for the Archivist in every round, also in one older than the edit.</summary>
public sealed record HostTerm(long CardId, string Term);

/// <summary>
/// What card operations of round <see cref="Round"/> are checked against: the adventure's cards as of that round, the names of the characters
/// no card may take (<see cref="Characters"/>: the round's player characters and those with a player today), and the adventure language (its
/// stop words). The same for a first pass and for a rebuild, so a rebuild accepts and refuses what the first pass did (ADR-0023). Besides,
/// <see cref="HostTerms"/> are the names and aliases the host gave cards, as they are now (#22, ADR-0030): a host edit is dated with the newest
/// final round, so the cards as of an older round do not show it, and a pass running further behind (or a rebuild) could otherwise give its name
/// to a second card.
/// </summary>
public sealed record CardContext(IReadOnlyList<EntityCard> Cards, IReadOnlyList<string> Characters, int Round, string Language,
    IReadOnlyList<HostTerm> HostTerms);

/// <summary>A card as the host writes it (#22): every field, or for a new card every field but its status (active).</summary>
public sealed record HostCardInput(string Name, string Kind, IReadOnlyList<string> Aliases, string Description, string Visibility, string Status);

/// <summary>
/// The server's validation of the Archivist's card operations (#18, spec §6, ADR-0023), operation by operation in the order they apply (new
/// cards, updates, notes, retirements), each against the cards as the operations before it left them. Invalid ones are dropped with a code:
/// <list type="bullet">
/// <item>a card named by an update, note or retirement must exist (its name or an alias, <see cref="StoryNames.Same"/>; or a card created
/// earlier in the same reply); where two cards answer to a name (a seeded NPC may share another card's name), the active one, then one
/// linked to a character, then the newest, is meant;</item>
/// <item>a new name or alias must not be another card's name or alias (retired ones included), nor a whole word of a player character's
/// name ("Mira" against "Mira Stone"); names and aliases are triggers, so a name must not be a single stop word of the adventure language
/// ("the", "Er"; "The Old Man" and "Nobody" are fine), and an alias must hold at least 3 letters and not be made of stop words only
/// ("the old one", "der Alte");</item>
/// <item>fields must be valid: a kind and visibility from their lists, a name and aliases of 1–60 code points, at most 8 aliases, a
/// description up to 600 and a note of 1–400;</item>
/// <item>a field whose newest value is pinned (the host's, #22) is never changed: only notes may be added to it. Retiring needs the status
/// unpinned;</item>
/// <item>a retired card is frozen: it takes notes, nothing else (<c>card_retired</c>); its name and aliases stay taken.</item>
/// <item>an update marked <c>dm_only</c> never changes a card that is public once the reply is applied (#68): the new description, name, kind or
/// alias becomes a DM-only note instead (so also on a pinned or retired card), and a secret <c>remove_alias</c>, or one that would make a card public,
/// is refused (<c>card_visibility</c>). On a DM-only card it is an ordinary update, as it is where the update makes the card DM-only.</item>
/// </list>
/// An update that would change nothing, or a note the card already has from the same round, is dropped as <c>card_unchanged</c>, so a
/// card's history holds only changes and a rebuild does not repeat a kept card's notes; it is logged but not counted as invalid.
/// </summary>
public static class CardRules
{
    /// <summary>The longest card description, in code points.</summary>
    public const int DescriptionMax = 600;

    /// <summary>The fewest letters an alias needs.</summary>
    public const int AliasMinLetters = 3;

    public const string Create = "create";
    public const string Update = "update";
    public const string Note = "note";
    public const string Retire = "retire";

    /// <summary>
    /// Words that never make a card name or alias on their own, per adventure language: articles, pronouns and common short words. A name or
    /// alias made only of them is refused.
    /// </summary>
    private static readonly Dictionary<string, HashSet<string>> StopWords = new(StringComparer.Ordinal)
    {
        ["en"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "i", "me", "my", "we", "us", "he", "it", "is", "of", "to", "in", "on", "at", "or", "so", "no", "be",
            "the", "and", "but", "not", "nor", "for", "you", "your", "yours", "she", "her", "hers", "him", "his", "its", "they", "them", "their",
            "theirs", "our", "ours", "mine", "this", "that", "these", "those", "who", "whom", "whose", "what", "which", "one", "ones", "all", "any",
            "some", "someone", "something", "somebody", "anyone", "anything", "everyone", "everything", "nobody", "nothing", "here", "there", "man",
            "woman", "men", "women", "sir", "lady", "old", "new", "yes", "now", "then", "with", "from", "into",
        },
        ["de"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "er", "es", "ich", "du", "im", "in", "zu", "an", "am", "um", "ob", "so", "ja", "da",
            "der", "die", "das", "den", "dem", "des", "ein", "eine", "einer", "einem", "einen", "eines", "und", "oder", "aber", "nicht", "sie",
            "ihr", "ihre", "ihm", "ihn", "ihnen", "sein", "seine", "seiner", "seinem", "seinen", "wir", "uns", "euch", "mich", "dich", "sich",
            "mir", "dir", "wer", "was", "wen", "wem", "man", "hier", "dort", "jemand", "etwas", "alle", "alles", "niemand", "nichts", "herr",
            "frau", "mann", "alt", "alte", "alter", "neu", "neue", "neuer", "mit", "von", "aus", "dies", "diese", "dieser", "jene", "jener",
        },
    };

    /// <summary>A card while a reply's operations apply one after another.</summary>
    private sealed class Working(long? id, int? created, int? round, string name, List<string> aliases, string kind, string description,
        string visibility, string status, IReadOnlyCollection<string> pinned, List<string> notesThisRound, bool linked = false)
    {
        /// <summary>Linked to a character (an NPC's card): it answers to a shared name before others.</summary>
        public bool Linked { get; } = linked;

        public CardTarget Target { get; } = new(id, created);

        /// <summary>The round an existing card was created in; null for one this reply creates.</summary>
        public int? Round { get; } = round;

        public string Name { get; set; } = name;

        public List<string> Aliases { get; set; } = aliases;

        public string Kind { get; set; } = kind;

        public string Description { get; set; } = description;

        public string Visibility { get; set; } = visibility;

        public string Status { get; set; } = status;

        public IReadOnlyCollection<string> Pinned { get; } = pinned;

        /// <summary>The notes the card has from the round being validated (a kept card's in a rebuild, or this reply's).</summary>
        public List<string> NotesThisRound { get; } = notesThisRound;

        public bool Retired => Status == EntityCards.Retired;

        public bool Answers(string name) => StoryNames.Same(Name, name) || Aliases.Exists(a => StoryNames.Same(a, name));
    }

    public static CardChanges Validate(CardRequest request, CardContext context)
    {
        var state = context.Cards.Select(c => new Working(c.Id, null, c.Round, c.Name, [.. c.Aliases], c.Kind, c.Description, c.Visibility, c.Status, c.Pinned,
            [.. c.Notes.Where(n => n.Round == context.Round).Select(n => n.Text)], c.CharacterId is not null)).ToList();
        var valid = new List<ValidCardChange>();
        var dropped = new List<string>();
        var created = 0;
        foreach (var (card, index) in request.NewCards.Select((c, i) => (c, i)))
        {
            if (index >= ArchivistSchema.MaxNewCards)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            var name = Name(card.Name);
            var aliases = Aliases(card.Aliases, name);
            var description = ArchivistRules.Clean(card.Description, multiline: false);
            if (NewCard(card, name, aliases, description, state, context) is { } error)
            {
                dropped.Add(error);
                continue;
            }
            var working = new Working(null, created++, null, name, aliases, card.Kind, description, card.Visibility, EntityCards.Active, [], []);
            state.Add(working);
            valid.Add(new ValidCardChange(Create, working.Target,
            [
                new(EntityCards.Name, name), new(EntityCards.Kind, card.Kind), new(EntityCards.Aliases, EntityCards.JoinAliases(aliases)),
                new(EntityCards.Description, description), new(EntityCards.Visibility, card.Visibility), new(EntityCards.Status, EntityCards.Active),
            ]));
        }
        dropped.AddRange(Enumerable.Repeat(ArchivistDrops.TooMany, Math.Max(0, request.Updates.Count - ArchivistSchema.MaxCardUpdates)));
        var updates = request.Updates.Take(ArchivistSchema.MaxCardUpdates).ToList();
        // Visibility first: what a DM-only change becomes depends on whether its card is public in the end, and an update that is refused decides nothing.
        // One that names its card by a name given in the same reply finds it in its own place, and may then only hide it.
        var early = new HashSet<ArchivistCardUpdate>(ReferenceEqualityComparer.Instance);
        foreach (var update in updates.Where(u => u.Field == EntityCards.Visibility && Find(state, u.Card) is not null))
        {
            early.Add(update);
            Apply(update);
        }
        foreach (var update in updates.Where(u => !early.Contains(u)))
        {
            if (update.Field == EntityCards.Visibility && update.Value == ArchivistSchema.Public && Find(state, update.Card) is not null)
            {
                dropped.Add(ArchivistDrops.CardVisibility);
                continue;
            }
            Apply(update);
        }
        request.Kept.ForEach(Apply);
        void Apply(ArchivistCardUpdate update)
        {
            if (Updated(update, state, context, out var change) is { } error)
            {
                dropped.Add(error);
                return;
            }
            valid.Add(change!);
        }
        foreach (var (note, index) in request.Notes.Select((n, i) => (n, i)))
        {
            if (index >= ArchivistSchema.MaxCardNotes)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            var text = ArchivistRules.Clean(note.Note, multiline: false);
            if (NoteError(note, text, state, out var card) is { } error)
            {
                dropped.Add(error);
                continue;
            }
            card!.NotesThisRound.Add(text);
            valid.Add(new ValidCardChange(Note, card.Target, [], text, note.Visibility));
        }
        foreach (var (retire, index) in request.Retired.Select((r, i) => (r, i)))
        {
            if (index >= ArchivistSchema.MaxRetiredCards)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            var text = ArchivistRules.Clean(retire.Note, multiline: false);
            var error = NoteError(retire, text, state, out var card);
            if (error is null && card!.Pinned.Contains(EntityCards.Status))
            {
                error = ArchivistDrops.CardPinned;
            }
            if (error is null && card!.Retired)
            {
                error = ArchivistDrops.CardRetired;
            }
            if (error is not null)
            {
                dropped.Add(error);
                continue;
            }
            card!.Status = EntityCards.Retired;
            card.NotesThisRound.Add(text);
            valid.Add(new ValidCardChange(Retire, card.Target, [new(EntityCards.Status, EntityCards.Retired)], text, retire.Visibility));
        }
        return new CardChanges(valid, dropped);
    }

    /// <summary>A card name or alias as the Archivist's text becomes one: cleaned like all its text, then normalized as every story name is.</summary>
    private static string Name(string text) => StoryNames.Normalize(ArchivistRules.Clean(text, multiline: false));

    /// <summary>A new card's aliases: cleaned, empty ones and the name itself left out, each once (ignoring case), in order.</summary>
    private static List<string> Aliases(List<string> aliases, string name)
    {
        var seen = new HashSet<string>(StoryNames.Comparer) { name };
        return [.. aliases.Select(Name).Where(a => a.Length > 0 && seen.Add(a))];
    }

    /// <summary>Why a new card is refused, or null.</summary>
    private static string? NewCard(ArchivistNewCard card, string name, List<string> aliases, string description, List<Working> state, CardContext context)
    {
        if (!ValidName(name) || StopWordName(name, context.Language))
        {
            return ArchivistDrops.CardName;
        }
        if (WordOfCharacter(name, context.Characters))
        {
            return ArchivistDrops.CardCharacter;
        }
        if (!EntityCards.Kinds.Contains(card.Kind))
        {
            return ArchivistDrops.CardKind;
        }
        if (!ValidVisibility(card.Visibility))
        {
            return ArchivistDrops.CardVisibility;
        }
        if (DmPrompts.Length(description) > DescriptionMax)
        {
            return ArchivistDrops.CardDescription;
        }
        if (aliases.Count > ArchivistSchema.MaxAliases || aliases.Exists(a => !ValidAlias(a, context.Language)))
        {
            return ArchivistDrops.CardAlias;
        }
        if (aliases.Exists(a => WordOfCharacter(a, context.Characters)))
        {
            return ArchivistDrops.CardCharacter;
        }
        // In a rebuild, a card it kept was created in this very round: creating it again changes nothing.
        if (state.Exists(c => c.Round == context.Round && StoryNames.Same(c.Name, name)))
        {
            return ArchivistDrops.CardUnchanged;
        }
        return Taken([name, .. aliases], null, state, context);
    }

    /// <summary>
    /// Why an update is refused (then <paramref name="change"/> is null), or null with the change it makes, already applied to the working
    /// state.
    /// </summary>
    private static string? Updated(ArchivistCardUpdate update, List<Working> state, CardContext context, out ValidCardChange? change)
    {
        change = null;
        var card = Find(state, update.Card);
        if (card is null)
        {
            return ArchivistDrops.CardUnknown;
        }
        if (!EntityCards.UpdateFields.Contains(update.Field))
        {
            return ArchivistDrops.CardField;
        }
        if (update.Visibility is { } given && !ValidVisibility(given))
        {
            return ArchivistDrops.CardVisibility;
        }
        if (update.Visibility == ArchivistSchema.DmOnly && update.Field == EntityCards.Visibility && update.Value == ArchivistSchema.Public)
        {
            return ArchivistDrops.CardVisibility;
        }
        if (update.Visibility == ArchivistSchema.DmOnly && update.Field != EntityCards.Visibility && card.Visibility == ArchivistSchema.Public)
        {
            return SecretNote(update, card, context.Language, out change);
        }
        if (card.Retired)
        {
            return ArchivistDrops.CardRetired;
        }
        var field = update.Field is EntityCards.AddAlias or EntityCards.RemoveAlias ? EntityCards.Aliases : update.Field;
        if (card.Pinned.Contains(field) || (update.Field == EntityCards.Name && card.Pinned.Contains(EntityCards.Aliases)
            && card.Aliases.Exists(a => StoryNames.Same(a, Name(update.Value)))))
        {
            return ArchivistDrops.CardPinned;
        }
        var value = update.Field is EntityCards.Kind or EntityCards.Visibility ? update.Value
            : update.Field == EntityCards.Description ? ArchivistRules.Clean(update.Value, multiline: false)
            : Name(update.Value);
        if (UpdateError(update.Field, value, card, state, context) is { } error)
        {
            return error;
        }
        change = new ValidCardChange(Update, card.Target, Apply(update.Field, value, card));
        return null;
    }

    /// <summary>The text of the DM-only note that keeps a secret change: a description as it is, another field's value in a short phrase.</summary>
    internal static string SecretNoteText(string language, string field, string value) => field == EntityCards.Description ? value : PromptTemplates.Render(language, field switch
    {
        EntityCards.Name => "card-secret-name",
        EntityCards.Kind => "card-secret-kind",
        _ => "card-secret-alias",
    }, new Dictionary<string, string> { ["value"] = value });

    /// <summary>
    /// A secret change of a public card as the DM-only note that keeps it (#68): a description as it is (up to <see cref="DescriptionMax"/>), a name,
    /// kind or alias in a short phrase of the adventure language. Why it is refused, or null with the note, already on the working card.
    /// </summary>
    private static string? SecretNote(ArchivistCardUpdate update, Working card, string language, out ValidCardChange? change)
    {
        change = null;
        var description = update.Field == EntityCards.Description;
        var value = description || update.Field == EntityCards.Kind ? ArchivistRules.Clean(update.Value, multiline: false) : Name(update.Value);
        var error = update.Field switch
        {
            EntityCards.Description => DmPrompts.Length(value) > DescriptionMax ? ArchivistDrops.CardDescription
                : value.Length == 0 || value == card.Description ? ArchivistDrops.CardUnchanged : null,
            EntityCards.Kind => !EntityCards.Kinds.Contains(value) ? ArchivistDrops.CardKind : value == card.Kind ? ArchivistDrops.CardUnchanged : null,
            EntityCards.Name => !ValidName(value) ? ArchivistDrops.CardName : card.Answers(value) ? ArchivistDrops.CardUnchanged : null,
            EntityCards.AddAlias => !ValidName(value) ? ArchivistDrops.CardAlias : card.Answers(value) ? ArchivistDrops.CardUnchanged : null,
            // Nothing to keep: the alias stays.
            _ => ArchivistDrops.CardVisibility,
        };
        if (error is not null)
        {
            return error;
        }
        var text = SecretNoteText(language, update.Field, value);
        if (card.NotesThisRound.Exists(n => StoryNames.Same(n, text)))
        {
            return ArchivistDrops.CardUnchanged;
        }
        card.NotesThisRound.Add(text);
        change = new ValidCardChange(Note, card.Target, [], text, ArchivistSchema.DmOnly);
        return null;
    }

    /// <summary>Why an update of <paramref name="field"/> to <paramref name="value"/> is refused, or null.</summary>
    private static string? UpdateError(string field, string value, Working card, List<Working> state, CardContext context) => field switch
    {
        EntityCards.Name => !ValidName(value) || StopWordName(value, context.Language) ? ArchivistDrops.CardName
            : value == card.Name ? ArchivistDrops.CardUnchanged
            : WordOfCharacter(value, context.Characters) ? ArchivistDrops.CardCharacter
            : Taken([value], card, state, context),
        EntityCards.Kind => !EntityCards.Kinds.Contains(value) ? ArchivistDrops.CardKind : value == card.Kind ? ArchivistDrops.CardUnchanged : null,
        EntityCards.Description => DmPrompts.Length(value) > DescriptionMax ? ArchivistDrops.CardDescription
            : value == card.Description ? ArchivistDrops.CardUnchanged
            : null,
        EntityCards.Visibility => !ValidVisibility(value) ? ArchivistDrops.CardVisibility : value == card.Visibility ? ArchivistDrops.CardUnchanged : null,
        EntityCards.AddAlias => !ValidName(value) || !ValidAlias(value, context.Language) ? ArchivistDrops.CardAlias
            : card.Answers(value) ? ArchivistDrops.CardUnchanged
            : card.Aliases.Count >= ArchivistSchema.MaxAliases ? ArchivistDrops.CardAlias
            : WordOfCharacter(value, context.Characters) ? ArchivistDrops.CardCharacter
            : Taken([value], card, state, context),
        _ => card.Aliases.Exists(a => StoryNames.Same(a, value)) ? null : ArchivistDrops.CardAlias,
    };

    /// <summary>Applies a valid update to the working card and returns the values it writes.</summary>
    private static List<CardFieldValue> Apply(string field, string value, Working card)
    {
        switch (field)
        {
            case EntityCards.Name:
                card.Name = value;
                // Renamed to one of its own aliases: the name is no longer an alias too.
                if (card.Aliases.Exists(a => StoryNames.Same(a, value)))
                {
                    card.Aliases = [.. card.Aliases.Where(a => !StoryNames.Same(a, value))];
                    return [new(EntityCards.Name, value), new(EntityCards.Aliases, EntityCards.JoinAliases(card.Aliases))];
                }
                return [new(EntityCards.Name, value)];
            case EntityCards.Kind:
                card.Kind = value;
                return [new(EntityCards.Kind, value)];
            case EntityCards.Description:
                card.Description = value;
                return [new(EntityCards.Description, value)];
            case EntityCards.Visibility:
                card.Visibility = value;
                return [new(EntityCards.Visibility, value)];
            case EntityCards.AddAlias:
                card.Aliases = [.. card.Aliases, value];
                return [new(EntityCards.Aliases, EntityCards.JoinAliases(card.Aliases))];
            default:
                card.Aliases = [.. card.Aliases.Where(a => !StoryNames.Same(a, value))];
                return [new(EntityCards.Aliases, EntityCards.JoinAliases(card.Aliases))];
        }
    }

    /// <summary>Why a note (or a retirement's note) is refused, or null with the card it names.</summary>
    private static string? NoteError(ArchivistCardNote note, string text, List<Working> state, out Working? card)
    {
        card = Find(state, note.Card);
        if (card is null)
        {
            return ArchivistDrops.CardUnknown;
        }
        if (text.Length == 0 || DmPrompts.Length(text) > ArchivistRules.NoteMax)
        {
            return ArchivistDrops.CardNote;
        }
        if (!ValidVisibility(note.Visibility))
        {
            return ArchivistDrops.CardVisibility;
        }
        return card.NotesThisRound.Exists(n => StoryNames.Same(n, text)) ? ArchivistDrops.CardUnchanged : null;
    }

    /// <summary>
    /// The card a name stands for (its name or an alias): the active one before a retired one, then one linked to a character (an NPC's card,
    /// so the NPC's own name finds it), then the newest; or null.
    /// </summary>
    private static Working? Find(List<Working> state, string named)
    {
        var name = Name(named);
        return name.Length == 0
            ? null
            : state.Select((c, i) => (Card: c, Order: i)).Where(c => c.Card.Answers(name)).OrderBy(c => c.Card.Retired).ThenByDescending(c => c.Card.Linked)
                .ThenByDescending(c => c.Order)
                .Select(c => c.Card).FirstOrDefault();
    }

    /// <summary>
    /// Whether any of <paramref name="names"/> is a player character's (<c>card_character</c>) or another card's (<c>card_exists</c>): another card
    /// of the round's, or a name or alias the host gave another card (#22), however recent.
    /// </summary>
    private static string? Taken(List<string> names, Working? self, List<Working> state, CardContext context)
    {
        if (names.Exists(n => context.Characters.Any(c => StoryNames.Same(c, n))))
        {
            return ArchivistDrops.CardCharacter;
        }
        return names.Exists(n => state.Exists(c => c != self && c.Answers(n)) || context.HostTerms.Any(h => h.CardId != self?.Target.Id && StoryNames.Same(h.Term, n)))
            ? ArchivistDrops.CardExists
            : null;
    }

    /// <summary>
    /// Why the host's card is refused, by the rules a new card of the Archivist's is checked by (#22, ADR-0030), or null; <paramref name="input"/>
    /// is cleaned already (<see cref="CleanHost"/>). <paramref name="self"/> is the card being edited (null for a new one), checked against
    /// <paramref name="cards"/> (every card of the adventure now) and the names of today's player characters. A name or alias the card already has
    /// is not checked again: an NPC's card that shares a name with another (ADR-0023), or one whose name a player character took later, can be
    /// edited without being renamed. A retired card is no longer frozen for the host, who may bring it back.
    /// </summary>
    public static string? HostCard(HostCardInput input, EntityCard? self, IReadOnlyList<EntityCard> cards, IReadOnlyList<string> characters, string language)
    {
        var known = self?.Terms.ToList() ?? [];
        bool Old(string term) => known.Exists(k => StoryNames.Same(k, term));
        if (!ValidName(input.Name) || (!Old(input.Name) && StopWordName(input.Name, language)))
        {
            return ArchivistDrops.CardName;
        }
        if (!EntityCards.Kinds.Contains(input.Kind))
        {
            return ArchivistDrops.CardKind;
        }
        if (!ValidVisibility(input.Visibility))
        {
            return ArchivistDrops.CardVisibility;
        }
        // The Archivist never sets a status by an update, so its codes have none for it: card_field stands for a status that is neither.
        if (input.Status is not (EntityCards.Active or EntityCards.Retired))
        {
            return ArchivistDrops.CardField;
        }
        if (DmPrompts.Length(input.Description) > DescriptionMax)
        {
            return ArchivistDrops.CardDescription;
        }
        if (input.Aliases.Count > ArchivistSchema.MaxAliases
            || input.Aliases.Any(a => !ValidName(a) || (!Old(a) && !ValidAlias(a, language))))
        {
            return ArchivistDrops.CardAlias;
        }
        List<string> added = [.. new[] { input.Name }.Concat(input.Aliases).Where(t => !Old(t))];
        if (added.Exists(t => WordOfCharacter(t, characters)))
        {
            return ArchivistDrops.CardCharacter;
        }
        return added.Exists(t => cards.Any(c => c.Id != self?.Id && c.Terms.Any(u => StoryNames.Same(u, t)))) ? ArchivistDrops.CardExists : null;
    }

    /// <summary>
    /// The host's card as it is stored: names and aliases cleaned like the Archivist's text and written as story names, empty aliases, the name
    /// itself and repeats (ignoring case) left out, and the description cleaned to one line.
    /// </summary>
    public static HostCardInput CleanHost(string name, string kind, IEnumerable<string> aliases, string description, string visibility, string status)
    {
        var clean = Name(name);
        return new HostCardInput(clean, kind, Aliases([.. aliases], clean), ArchivistRules.Clean(description, multiline: false).Trim(), visibility, status);
    }

    /// <summary>A note the host appends, cleaned to one line like the Archivist's; valid when it holds 1 to 400 code points.</summary>
    public static string CleanNote(string text) => ArchivistRules.Clean(text, multiline: false).Trim();

    /// <summary>Whether a cleaned note fits (1 to 400 code points).</summary>
    public static bool ValidNote(string text) => text.Length > 0 && DmPrompts.Length(text) <= ArchivistRules.NoteMax;

    /// <summary>Whether an alias is a whole word (or words) of a player character's name: it would fire whenever the character is named.</summary>
    private static bool WordOfCharacter(string alias, IReadOnlyList<string> characters) => characters.Any(c => AliasMatcher.Mentions(c, alias));

    /// <summary>An alias holds at least <see cref="AliasMinLetters"/> letters and is not made of stop words of the adventure language only.</summary>
    private static bool ValidAlias(string alias, string language) =>
        alias.EnumerateRunes().Count(Rune.IsLetter) >= AliasMinLetters && !StopWordsOnly(alias, language);

    /// <summary>
    /// Single words that are names but also common words, which a card may be named by but which never trigger it (<see cref="CommonWord"/>):
    /// given names and surnames that are ordinary words in English or German.
    /// </summary>
    private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "will", "may", "can", "mark", "bill", "pat", "sue", "art", "ray", "rich", "hope", "grace", "faith", "joy", "dawn", "june", "april",
        "august", "rose", "summer", "chase", "hunter", "baker", "smith", "cook", "miller", "young", "king", "page", "bell", "brown", "white",
        "green", "black", "wolf", "fox", "hart", "mann", "kann", "muss", "soll", "darf", "mag", "hat", "ist", "war", "wird", "gut", "kurz",
        "lang", "klein", "gross", "groß", "schmidt", "müller", "meier", "koch", "bauer", "jäger", "fuchs", "graf", "kaiser",
    };

    /// <summary>
    /// Whether a term is a single common word in either language: a stop word of English or German, or a name that is an ordinary word
    /// (<see cref="CommonNames"/>), compared ignoring case. A card may carry such a name, but it never triggers the card (ADR-0023).
    /// </summary>
    public static bool CommonWord(string term)
    {
        var word = StoryNames.Normalize(term).Trim('.', ',', '\'', '’', '-');
        return word.Length > 0 && !word.Contains(' ', StringComparison.Ordinal)
            && (CommonNames.Contains(word) || StopWords.Values.Any(words => words.Contains(word)));
    }

    /// <summary>Words that may be a card's whole name although they are stop words for aliases: names and epithets ("Nobody", "Sir", "Mann").</summary>
    private static readonly HashSet<string> NameWords = new(StringComparer.OrdinalIgnoreCase) { "an", "nobody", "sir", "mann", "von" };

    /// <summary>
    /// Whether a card name is a single stop word ("the", "Er"): names of two or more words ("The Old Man", "Der Alte", "The Mine") name a
    /// thing even when every word is common, and a few stop words are names too (<see cref="NameWords"/>).
    /// </summary>
    private static bool StopWordName(string name, string language) =>
        !name.Contains(' ', StringComparison.Ordinal) && !NameWords.Contains(name.Trim('.', ',', '\'', '’', '-')) && StopWordsOnly(name, language);

    /// <summary>Whether a name or alias is made of stop words of the adventure language only (English for any other language).</summary>
    private static bool StopWordsOnly(string name, string language)
    {
        var stop = StopWords.GetValueOrDefault(language) ?? StopWords["en"];
        return name.Split(' ').All(word => stop.Contains(word.Trim('.', ',', '\'', '’', '-')));
    }

    private static bool ValidName(string name) => name.Length > 0 && DmPrompts.Length(name) <= ArchivistRules.EntityMax;

    private static bool ValidVisibility(string visibility) => visibility is ArchivistSchema.Public or ArchivistSchema.DmOnly;
}
