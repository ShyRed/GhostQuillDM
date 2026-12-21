namespace GhostQuillDM.Memory;

/// <summary>A note of an entity card: the round it came from, its text, visibility and where it came from (archivist, character, host).</summary>
public sealed record CardNote(int Round, string Text, string Visibility, string Source);

/// <summary>One value a card's field was given: its round, field, value (aliases one per line), whether it is pinned, and its source.</summary>
public sealed record CardValue(int Round, string Field, string Value, bool Pinned, string Source);

/// <summary>
/// An entity card as of some round (#18, ADR-0023): the newest value of each field, the fields whose newest value is pinned, and its notes.
/// <see cref="Round"/> is the round it was created in; <see cref="Origin"/> is <c>archivist</c>, <c>character</c> (seeded from the
/// character <see cref="CharacterId"/> turned into an NPC) or <c>host</c> (made by the host in the Codex, #22).
/// </summary>
public sealed record EntityCard(long Id, int Round, string Origin, long? CharacterId, string Name, string Kind, IReadOnlyList<string> Aliases,
    string Description, string Visibility, string Status, IReadOnlyCollection<string> Pinned, IReadOnlyList<CardNote> Notes)
{
    /// <summary>Its name and aliases: what the alias trigger looks for and what an Archivist operation may name it by.</summary>
    public IEnumerable<string> Terms => [Name, .. Aliases];

    public bool IsPinned(string field) => Pinned.Contains(field);
}

/// <summary>The vocabulary of entity cards (#18, spec §6) and how a card's state is folded from its values.</summary>
public static class EntityCards
{
    public const string Npc = "npc";
    public const string Place = "place";
    public const string Item = "item";
    public const string Faction = "faction";
    public const string Quest = "quest";

    /// <summary>What a card can be about.</summary>
    public static readonly IReadOnlyList<string> Kinds = [Npc, Place, Item, Faction, Quest];

    public const string Name = "name";
    public const string Kind = "kind";
    public const string Aliases = "aliases";
    public const string Description = "description";
    public const string Visibility = "visibility";
    public const string Status = "status";

    /// <summary>The fields a card's state has; each may be pinned.</summary>
    public static readonly IReadOnlyList<string> Fields = [Name, Kind, Aliases, Description, Visibility, Status];

    public const string AddAlias = "add_alias";
    public const string RemoveAlias = "remove_alias";

    /// <summary>What an Archivist update may change: the status only by retiring, the aliases one at a time.</summary>
    public static readonly IReadOnlyList<string> UpdateFields = [Name, Kind, Description, Visibility, AddAlias, RemoveAlias];

    public const string Active = "active";
    public const string Retired = "retired";

    public const string FromArchivist = "archivist";
    public const string FromCharacter = "character";
    public const string FromHost = "host";

    /// <summary>The alias list as a value is stored: one alias per line (an alias never holds a line break).</summary>
    public static string JoinAliases(IEnumerable<string> aliases) => string.Join('\n', aliases);

    public static IReadOnlyList<string> SplitAliases(string value) => value.Length == 0 ? [] : value.Split('\n');

    /// <summary>
    /// The card as of round <paramref name="asOf"/> (null: now) from its values and notes in the order they were made (by round, then id): each
    /// field takes its newest value up to that round, a field is pinned when that value is, and the character link counts from the round it
    /// was made in (<paramref name="linkedRound"/>). Null if the card did not exist yet.
    /// </summary>
    public static EntityCard? Fold(long id, int round, string origin, long? characterId, int? linkedRound, IEnumerable<CardValue> values,
        IEnumerable<CardNote> notes, int? asOf = null)
    {
        if (asOf is { } until && round > until)
        {
            return null;
        }
        var link = asOf is { } at && (linkedRound ?? round) > at ? null : characterId;
        var current = new Dictionary<string, CardValue>(StringComparer.Ordinal);
        foreach (var value in values.Where(v => asOf is null || v.Round <= asOf))
        {
            current[value.Field] = value;
        }
        string Of(string field, string fallback) => current.TryGetValue(field, out var v) ? v.Value : fallback;
        return new EntityCard(id, round, origin, link, Of(Name, ""), Of(Kind, Npc), SplitAliases(Of(Aliases, "")), Of(Description, ""),
            Of(Visibility, ArchivistSchema.Public), Of(Status, Active), [.. current.Values.Where(v => v.Pinned).Select(v => v.Field)],
            [.. notes.Where(n => asOf is null || n.Round <= asOf)]);
    }

    /// <summary>
    /// A card's terms that trigger it (#18, ADR-0023): its name and aliases, less those that are, or are a whole word of, a player character's
    /// name, and less single words that are common in either language (<see cref="CardRules.CommonWord"/>: "An", "Will", "Mann"). The Archivist
    /// never gives a card a player character's name, but a player character can take a card's name later (names are never refused for cards'
    /// sake, which would tell players of secret cards), or a rebuild can keep an older card: the character's own mentions then never bring the
    /// card in. A card may be named by a common word ("Nobody", "Will"), but "she sees an owl" must not bring in "An": such a card is
    /// triggered by its other aliases only. #19 uses it too.
    /// </summary>
    public static IEnumerable<string> TriggerTerms(EntityCard card, IReadOnlyList<string> players) =>
        card.Terms.Where(t => !CardRules.CommonWord(t) && !OfPlayer(t, players));

    /// <summary>Whether a term is, or is a whole word of, a player character's name.</summary>
    private static bool OfPlayer(string term, IReadOnlyList<string> players) => players.Any(p => AliasMatcher.Mentions(p, term));

    /// <summary>Whether one of a card's terms is, or is a whole word of, a player character's name (logged and marked in the admin view).</summary>
    public static bool SharesPlayerName(EntityCard card, IReadOnlyList<string> players) => card.Terms.Any(t => OfPlayer(t, players));

    /// <summary>
    /// The card each name stands for, by <see cref="StoryNames.Same"/> with a card's name or alias: how a fact's entity names link to cards
    /// (#18). The Archivist cannot give two cards one name, but an NPC's seeded card may share another card's name: then the active card, then
    /// one linked to a character (so an NPC's own name finds its card), then the newest, is meant, as when the Archivist names a card. A term
    /// that is, or is a whole word of, a current player character's name links nothing: a fact about the player character "Kael" is not about
    /// a card "Kael" (<see cref="TriggerTerms"/>).
    /// </summary>
    public static Dictionary<string, long> ByName(IEnumerable<EntityCard> cards, IReadOnlyList<string> players)
    {
        var byName = new Dictionary<string, long>(StoryNames.Comparer);
        foreach (var card in cards.OrderBy(c => c.Status == Retired).ThenByDescending(c => c.CharacterId is not null).ThenByDescending(c => c.Id))
        {
            foreach (var term in card.Terms.Where(t => !OfPlayer(t, players)).Select(StoryNames.Normalize).Where(t => t.Length > 0))
            {
                byName.TryAdd(term, card.Id);
            }
        }
        return byName;
    }
}
