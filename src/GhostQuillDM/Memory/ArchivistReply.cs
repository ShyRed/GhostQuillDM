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

/// <summary>The Archivist's reply to one round (ADR-0021), as the JSON chat reads it; the server validates it before anything is stored.</summary>
public sealed record ArchivistReply(string RoundSummary, long SummaryImportance, List<ArchivistFact> Facts, List<ArchivistThreadChange> ThreadChanges,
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

    /// <summary>
    /// The schema, using only what local servers enforce by grammar (docs/research/local-llm-servers.md §2): integer bounds, string enums,
    /// <c>maxItems</c>, every property required and no others. String lengths are not enforceable there; the server checks them.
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
        ("scene_ended", JsonSchema.Boolean("Whether this round closed a scene: the place, time or situation clearly ends here.")));

    /// <summary>
    /// The schema's shape without its bounds (<see cref="JsonSchema.WithoutBounds"/>): what a reply is checked against, so that
    /// <see cref="ArchivistRules"/> drops an operation out of bounds (an importance of 11, a 13th fact, an unknown visibility) instead of the
    /// whole reply being refused. The server still gets <see cref="Schema"/>, whose bounds its grammar enforces.
    /// </summary>
    public static readonly JsonSchema Shape = Schema.WithoutBounds();
}

/// <summary>Source-generated JSON metadata for the Archivist's reply, whose fields are snake_case.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ArchivistReply))]
internal sealed partial class MemoryJsonContext : JsonSerializerContext;
