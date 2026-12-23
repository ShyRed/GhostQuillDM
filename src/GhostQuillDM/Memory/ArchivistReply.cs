using System.Text.Json.Serialization;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Memory;

/// <summary>
/// One fact as the Archivist writes it: its text, importance (1–10; read as a long, so a far too large number is dropped as one fact, not the whole
/// reply), visibility and the names of the entities it concerns.
/// </summary>
public sealed record ArchivistFact(string Text, long Importance, string Visibility, List<string> Entities);

/// <summary>
/// One change to an open thread as the Archivist writes it: <see cref="Op"/> is <c>open</c>, <c>update</c> or <c>resolve</c>;
/// <see cref="Thread"/> is the new thread's title (open) or the open thread's number or title (update, resolve).
/// </summary>
public sealed record ArchivistThreadChange(string Op, string Thread, string Note);

/// <summary>A new entity card as the Archivist writes it (#18): its name, kind, aliases, description and visibility.</summary>
public sealed record ArchivistNewCard(string Name, string Kind, List<string> Aliases, string Description, string Visibility);

/// <summary>
/// A change to one field of a card (#18): <see cref="Card"/> names the card (its name or an alias), <see cref="Field"/> is <c>name</c>,
/// <c>kind</c>, <c>description</c>, <c>visibility</c>, <c>add_alias</c> or <c>remove_alias</c>, and <see cref="Value"/> its new value.
/// <see cref="Visibility"/> says whether the change itself is public or <c>dm_only</c> (#68): a DM-only change never reaches a public card's fields,
/// it is kept as a DM-only note (<see cref="CardRules"/>). A reply that leaves it out (null) is read as public, and guarded like any public text.
/// </summary>
public sealed record ArchivistCardUpdate(string Card, string Field, string Value, string? Visibility = null);

/// <summary>A note appended to a card, or the reason a card is retired (#18): the card (its name or an alias), the note and its visibility.</summary>
public sealed record ArchivistCardNote(string Card, string Note, string Visibility);

/// <summary>
/// The Archivist's reply to one round (ADR-0021, ADR-0023), as the JSON chat reads it; the server validates it before anything is stored. The
/// card operations (#18) apply in this order: new cards, updates, notes, retirements.
/// </summary>
public sealed record ArchivistReply(string RoundSummary, long SummaryImportance, List<ArchivistFact> Facts, List<ArchivistThreadChange> ThreadChanges,
    List<ArchivistNewCard> NewCards, List<ArchivistCardUpdate> CardUpdates, List<ArchivistCardNote> CardNotes, List<ArchivistCardNote> RetiredCards,
    bool SceneEnded);

/// <summary>The Archivist's reply schema and its field names (snake_case, as the prompt describes them).</summary>
public static class ArchivistSchema
{
    /// <summary>The most facts one round may give: more would be noise (the research capped them at 8; a busy round may need a few more).</summary>
    public const int MaxFacts = 12;

    /// <summary>The most thread changes one round may give.</summary>
    public const int MaxThreadChanges = 8;

    /// <summary>The most entity names one fact may carry.</summary>
    public const int MaxEntities = 8;

    public const string Open = "open";
    public const string Update = "update";
    public const string Resolve = "resolve";
    public const string Public = "public";
    public const string DmOnly = "dm_only";

    /// <summary>The kinds of memory (<c>memories.kind</c>): a round's summary, or a fact.</summary>
    public const string RoundSummary = "round_summary";
    public const string Fact = "fact";

    /// <summary>The most new cards one round may give.</summary>
    public const int MaxNewCards = 8;

    /// <summary>The most card updates one round may give.</summary>
    public const int MaxCardUpdates = 8;

    /// <summary>The most card notes one round may give.</summary>
    public const int MaxCardNotes = 8;

    /// <summary>The most cards one round may retire.</summary>
    public const int MaxRetiredCards = 4;

    /// <summary>The most aliases a card may have.</summary>
    public const int MaxAliases = 8;

    /// <summary>
    /// The schema, using only what local servers enforce by grammar (docs/research/local-llm-servers.md §2): integer bounds, string enums,
    /// <c>maxItems</c>, every property required and no others. String lengths are not enforceable there; the server checks them. A provider that
    /// refuses the integer bounds and <c>maxItems</c>, as Anthropic does, gets the schema without them (<see cref="JsonSchema.WithoutNumberBounds"/>).
    /// </summary>
    public static readonly JsonSchema Schema = JsonSchema.Object(
        ("round_summary", JsonSchema.String("A few sentences: what happened in this round.")),
        ("summary_importance", JsonSchema.Integer("How much this round matters for the story later, from 1 to 10.", 1, 10)),
        ("facts", JsonSchema.Array(JsonSchema.Object(
            ("text", JsonSchema.String("One true statement about the story, as of this round.")),
            ("importance", JsonSchema.Integer("How much the fact matters for the story later, from 1 to 10.", 1, 10)),
            ("visibility", JsonSchema.Enum("public: the players' characters know it; dm_only: a secret only the DM knows.", Public, DmOnly)),
            ("entities", JsonSchema.Array(JsonSchema.String("The name of a person, creature, place, item, faction or quest."), MaxEntities))),
            MaxFacts)),
        ("thread_changes", JsonSchema.Array(JsonSchema.Object(
            ("op", JsonSchema.Enum("open a new thread, update an open one, or resolve an open one.", Open, Update, Resolve)),
            ("thread", JsonSchema.String("open: the new thread's short title; update and resolve: the open thread's number, e.g. \"#2\".")),
            ("note", JsonSchema.String("What changed, in one sentence."))),
            MaxThreadChanges)),
        ("new_cards", JsonSchema.Array(JsonSchema.Object(
            ("name", JsonSchema.String("The new card's name: the person, creature, place, item, faction or quest as the story names it.")),
            ("kind", JsonSchema.Enum("What it is.", [.. EntityCards.Kinds])),
            ("aliases", JsonSchema.Array(JsonSchema.String("Another name the story uses for it."), MaxAliases)),
            ("description", JsonSchema.String("What it is and what matters about it, in one or two sentences.")),
            ("visibility", JsonSchema.Enum("public: the players' characters know it exists; dm_only: a secret only the DM knows.", Public, DmOnly))),
            MaxNewCards)),
        ("card_updates", JsonSchema.Array(JsonSchema.Object(
            ("card", JsonSchema.String("The card's name or one of its aliases.")),
            ("field", JsonSchema.Enum("What to change.", [.. EntityCards.UpdateFields])),
            ("value", JsonSchema.String("The new value; for add_alias and remove_alias the alias.")),
            ("visibility", JsonSchema.Enum("public: the players' characters know the new value; dm_only: a secret only the DM knows.", Public, DmOnly)
                .MayBeMissing())),
            MaxCardUpdates)),
        ("card_notes", JsonSchema.Array(JsonSchema.Object(
            ("card", JsonSchema.String("The card's name or one of its aliases.")),
            ("note", JsonSchema.String("What the card should remember from this round, in one sentence.")),
            ("visibility", JsonSchema.Enum("public: the players' characters know it; dm_only: a secret only the DM knows.", Public, DmOnly))),
            MaxCardNotes)),
        ("retired_cards", JsonSchema.Array(JsonSchema.Object(
            ("card", JsonSchema.String("The card's name or one of its aliases.")),
            ("note", JsonSchema.String("Why it leaves the story, in one sentence.")),
            ("visibility", JsonSchema.Enum("public: the players' characters know it; dm_only: a secret only the DM knows.", Public, DmOnly))),
            MaxRetiredCards)),
        ("scene_ended", JsonSchema.Boolean("Whether this round closed a scene: the place, time or situation clearly ends here.")));

    /// <summary>
    /// The schema's shape without its bounds (<see cref="JsonSchema.WithoutBounds"/>): what a reply is checked against, so that
    /// <see cref="ArchivistRules"/> drops an operation out of bounds (an importance of 11, a 13th fact, an unknown visibility) instead of the
    /// whole reply being refused. The provider still gets <see cref="Schema"/>, whose bounds its grammar
    /// enforces if it takes them.
    /// </summary>
    public static readonly JsonSchema Shape = Schema.WithoutBounds();
}

/// <summary>Source-generated JSON metadata for the Archivist's reply, whose fields are snake_case.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ArchivistReply))]
internal sealed partial class MemoryJsonContext : JsonSerializerContext;
