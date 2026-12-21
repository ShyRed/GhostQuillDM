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

/// <summary>The card operations of an Archivist reply as it gave them, kept so they can be checked again against the cards when stored.</summary>
public sealed record CardRequest(List<ArchivistNewCard> NewCards, List<ArchivistCardUpdate> Updates, List<ArchivistCardNote> Notes,
    List<ArchivistCardNote> Retired)
{
    public static readonly CardRequest None = new([], [], [], []);
}

/// <summary>
/// The server's validation of the Archivist's card operations (#18, spec §6, ADR-0023), operation by operation in the order they apply (new
/// cards, updates, notes, retirements), each against the cards as the operations before it left them. Invalid ones are dropped with a code:
/// <list type="bullet">
/// <item>a card named by an update, note or retirement must exist (its name or an alias, <see cref="AliasMatcher.SameName"/>; or a card
/// created earlier in the same reply);</item>
/// <item>a new name or alias must not be another card's name or alias, nor a player character's name (names are unique among an adventure's
/// cards, retired ones included, so a name stands for one card);</item>
/// <item>fields must be valid: a kind and visibility from their lists, a name and aliases of 1–60 code points, at most 8 aliases, a
/// description up to 600 and a note of 1–400;</item>
/// <item>a field whose newest value is pinned (the host's, #22) is never changed: only notes may be added to it. Retiring needs the status
/// unpinned.</item>
/// </list>
/// An update that would change nothing is dropped too, so a card's history holds only changes.
/// </summary>
public static class CardRules
{
    /// <summary>The longest card description, in code points.</summary>
    public const int DescriptionMax = 600;

    public const string Create = "create";
    public const string Update = "update";
    public const string Note = "note";
    public const string Retire = "retire";

    /// <summary>A card while a reply's operations apply one after another.</summary>
    private sealed class Working(long? id, int? created, string name, List<string> aliases, string kind, string description, string visibility,
        string status, IReadOnlyCollection<string> pinned)
    {
        public CardTarget Target { get; } = new(id, created);

        public string Name { get; set; } = name;

        public List<string> Aliases { get; set; } = aliases;

        public string Kind { get; set; } = kind;

        public string Description { get; set; } = description;

        public string Visibility { get; set; } = visibility;

        public string Status { get; set; } = status;

        public IReadOnlyCollection<string> Pinned { get; } = pinned;

        public bool Answers(string name) => AliasMatcher.SameName(Name, name) || Aliases.Exists(a => AliasMatcher.SameName(a, name));
    }

    public static CardChanges Validate(CardRequest request, IReadOnlyList<EntityCard> cards, IReadOnlyList<string> characters)
    {
        var state = cards.Select(c => new Working(c.Id, null, c.Name, [.. c.Aliases], c.Kind, c.Description, c.Visibility, c.Status, c.Pinned)).ToList();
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
            var name = ArchivistRules.Clean(card.Name, multiline: false);
            var aliases = Aliases(card.Aliases, name);
            var description = ArchivistRules.Clean(card.Description, multiline: false);
            if (NewCard(card, name, aliases, description, state, characters) is { } error)
            {
                dropped.Add(error);
                continue;
            }
            var working = new Working(null, created++, name, aliases, card.Kind, description, card.Visibility, EntityCards.Active, []);
            state.Add(working);
            valid.Add(new ValidCardChange(Create, working.Target,
            [
                new(EntityCards.Name, name), new(EntityCards.Kind, card.Kind), new(EntityCards.Aliases, EntityCards.JoinAliases(aliases)),
                new(EntityCards.Description, description), new(EntityCards.Visibility, card.Visibility), new(EntityCards.Status, EntityCards.Active),
            ]));
        }
        foreach (var (update, index) in request.Updates.Select((u, i) => (u, i)))
        {
            if (index >= ArchivistSchema.MaxCardUpdates)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            if (Updated(update, state, characters, out var change) is { } error)
            {
                dropped.Add(error);
                continue;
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
            valid.Add(new ValidCardChange(Note, card!.Target, [], text, note.Visibility));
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
            if (error is null && card!.Status == EntityCards.Retired)
            {
                error = ArchivistDrops.CardRetired;
            }
            if (error is not null)
            {
                dropped.Add(error);
                continue;
            }
            card!.Status = EntityCards.Retired;
            valid.Add(new ValidCardChange(Retire, card.Target, [new(EntityCards.Status, EntityCards.Retired)], text, retire.Visibility));
        }
        return new CardChanges(valid, dropped);
    }

    /// <summary>A new card's aliases: cleaned, empty ones and the name itself left out, each once (ignoring case), in order.</summary>
    private static List<string> Aliases(List<string> aliases, string name)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AliasMatcher.Key(name) };
        return [.. aliases.Select(a => ArchivistRules.Clean(a, multiline: false)).Where(a => a.Length > 0 && seen.Add(AliasMatcher.Key(a)))];
    }

    /// <summary>Why a new card is refused, or null.</summary>
    private static string? NewCard(ArchivistNewCard card, string name, List<string> aliases, string description, List<Working> state,
        IReadOnlyList<string> characters)
    {
        if (!ValidName(name))
        {
            return ArchivistDrops.CardName;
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
        if (aliases.Count > ArchivistSchema.MaxAliases || aliases.Exists(a => !ValidName(a)))
        {
            return ArchivistDrops.CardAlias;
        }
        return Taken([name, .. aliases], null, state, characters);
    }

    /// <summary>
    /// Why an update is refused (then <paramref name="change"/> is null), or null with the change it makes, already applied to the working
    /// state.
    /// </summary>
    private static string? Updated(ArchivistCardUpdate update, List<Working> state, IReadOnlyList<string> characters, out ValidCardChange? change)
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
        var field = update.Field is EntityCards.AddAlias or EntityCards.RemoveAlias ? EntityCards.Aliases : update.Field;
        if (card.Pinned.Contains(field))
        {
            return ArchivistDrops.CardPinned;
        }
        var value = ArchivistRules.Clean(update.Value, multiline: false);
        var error = update.Field switch
        {
            EntityCards.Name => !ValidName(value) ? ArchivistDrops.CardName
                : value == card.Name ? ArchivistDrops.CardUnchanged
                : Taken([value], card, state, characters),
            EntityCards.Kind => !EntityCards.Kinds.Contains(value) ? ArchivistDrops.CardKind : value == card.Kind ? ArchivistDrops.CardUnchanged : null,
            EntityCards.Description => value.Length == 0 || DmPrompts.Length(value) > DescriptionMax ? ArchivistDrops.CardDescription
                : value == card.Description ? ArchivistDrops.CardUnchanged
                : null,
            EntityCards.Visibility => !ValidVisibility(value) ? ArchivistDrops.CardVisibility : value == card.Visibility ? ArchivistDrops.CardUnchanged : null,
            EntityCards.AddAlias => !ValidName(value) ? ArchivistDrops.CardAlias
                : card.Answers(value) ? ArchivistDrops.CardUnchanged
                : card.Aliases.Count >= ArchivistSchema.MaxAliases ? ArchivistDrops.CardAlias
                : Taken([value], card, state, characters),
            _ => card.Aliases.Exists(a => AliasMatcher.SameName(a, value)) ? null : ArchivistDrops.CardAlias,
        };
        if (error is not null)
        {
            return error;
        }
        string stored;
        switch (update.Field)
        {
            case EntityCards.Name:
                stored = card.Name = value;
                break;
            case EntityCards.Kind:
                stored = card.Kind = value;
                break;
            case EntityCards.Description:
                stored = card.Description = value;
                break;
            case EntityCards.Visibility:
                stored = card.Visibility = value;
                break;
            case EntityCards.AddAlias:
                card.Aliases = [.. card.Aliases, value];
                stored = EntityCards.JoinAliases(card.Aliases);
                break;
            default:
                card.Aliases = [.. card.Aliases.Where(a => !AliasMatcher.SameName(a, value))];
                stored = EntityCards.JoinAliases(card.Aliases);
                break;
        }
        change = new ValidCardChange(Update, card.Target, [new(field, stored)]);
        return null;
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
        return ValidVisibility(note.Visibility) ? null : ArchivistDrops.CardVisibility;
    }

    /// <summary>The card a name stands for (its name or an alias), or null.</summary>
    private static Working? Find(List<Working> state, string named)
    {
        var name = ArchivistRules.Clean(named, multiline: false);
        return name.Length == 0 ? null : state.Find(c => c.Answers(name));
    }

    /// <summary>Whether any of <paramref name="names"/> is a player character's (<c>card_character</c>) or another card's (<c>card_exists</c>).</summary>
    private static string? Taken(List<string> names, Working? self, List<Working> state, IReadOnlyList<string> characters)
    {
        if (names.Exists(n => characters.Any(c => AliasMatcher.SameName(c, n))))
        {
            return ArchivistDrops.CardCharacter;
        }
        return names.Exists(n => state.Exists(c => c != self && c.Answers(n))) ? ArchivistDrops.CardExists : null;
    }

    private static bool ValidName(string name) => name.Length > 0 && DmPrompts.Length(name) <= ArchivistRules.EntityMax;

    private static bool ValidVisibility(string visibility) => visibility is ArchivistSchema.Public or ArchivistSchema.DmOnly;
}
