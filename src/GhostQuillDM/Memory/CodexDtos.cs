using System.Diagnostics;

namespace GhostQuillDM.Memory;

/// <summary>
/// A character as the Codex shows it (#22): the parts of its sheet everyone at the table sees anyway (name, concept, appearance), where it stands
/// (<c>playing</c>, <c>written_out</c>, <c>npc</c>), whether it is Down or dead, and who plays it, if anyone.
/// </summary>
public sealed record CodexCharacter(long Id, string Name, string Concept, string Appearance, string Status, bool Down, bool Dead, string? Player);

/// <summary>
/// An entity card as the Codex shows it (#22): its state now, the fields the host pinned, where it came from (<c>archivist</c>, <c>character</c>,
/// <c>host</c>), the character it stands for (an NPC's card) and its notes. A player sees public cards only, with their public notes, and no
/// <see cref="Id"/>: card ids count every card, so the gaps between public ones would tell how many secret ones there are (ADR-0030). The host also
/// gets its <see cref="Version"/> (its newest value's row id), which an edit sends back: an edit of a card changed since is refused.
/// </summary>
public sealed record CodexCard(long? Id, string Name, string Kind, List<string> Aliases, string Description, string Visibility, string Status, int Round,
    string Origin, long? CharacterId, List<string> Pinned, List<CardNote> Notes, long? Version = null);

/// <summary>
/// A closed chapter in the Codex: its number, rounds, summary (empty when its rounds had none) and whether the host pinned it. The host's edits name
/// it by <see cref="FirstRound"/>, which a rebuild never changes for a chapter it keeps, while numbers shift.
/// </summary>
public sealed record CodexChapter(int Number, int FirstRound, int LastRound, string Summary, bool Pinned)
{
    public static CodexChapter From(ChapterView chapter) => new(chapter.Number, chapter.FirstRound, chapter.LastRound, chapter.Summary, chapter.Pinned);
}

/// <summary>The current synopsis in the Codex: the chapters it covers (through <see cref="ThroughRound"/>), its text, and whether the host pinned it.</summary>
public sealed record CodexSynopsis(int ThroughRound, int Chapters, string Text, bool Pinned)
{
    public static CodexSynopsis From(SynopsisView synopsis) => new(synopsis.ThroughRound, synopsis.Chapters, synopsis.Text, synopsis.Pinned);
}

/// <summary>A plot thread, for the host's view of secrets only (#22, ADR-0030): its title, the round that opened it, its status and its newest note.</summary>
public sealed record CodexThread(long Id, string Title, int Round, string Status, string Note);

/// <summary>A DM-only fact, for the host's view of secrets only: its round, text and importance.</summary>
public sealed record CodexFact(int Round, string Text, int Importance);

/// <summary>
/// An adventure's Codex (<c>GET /api/adventures/{id}/codex</c>, #22, spec §6 Codex, ADR-0030): the public memory everyone at the table reads, the
/// characters, the public entity cards with their public notes, the closed chapters and the synopsis. <see cref="Secrets"/> says whether this is the
/// host's view with everything DM-only (asked for with <c>?secrets=true</c>): then the cards include the DM-only ones and the DM-only notes, and
/// <see cref="Threads"/> and <see cref="Facts"/> are set. <see cref="Host"/>: the viewer is the host (who may ask for the secrets);
/// <see cref="CanEdit"/>: the viewer is the host and the adventure is Active or Paused.
/// </summary>
public sealed record CodexResponse(long AdventureId, string Title, string State, bool Host, bool CanEdit, bool Secrets, List<CodexCharacter> Characters,
    List<CodexCard> Cards, List<CodexChapter> Chapters, CodexSynopsis? Synopsis, List<CodexThread>? Threads = null, List<CodexFact>? Facts = null);

/// <summary>
/// The host's card (#22): every field; a missing one is refused (<c>invalid_request</c>). For a new card <see cref="Status"/> and
/// <see cref="Version"/> may be left out (active). Aliases are the whole list. An edit names the <see cref="Version"/> of the card it was made
/// from (<see cref="CodexCard.Version"/>), so it never overwrites what changed since, a visibility the Archivist set to DM-only least of all.
/// </summary>
public sealed record CodexCardRequest(string? Name, string? Kind, List<string>? Aliases, string? Description, string? Visibility, string? Status,
    long? Version = null);

/// <summary>A note the host appends to a card (#22), with its visibility.</summary>
public sealed record CodexNoteRequest(string? Text, string? Visibility);

/// <summary>
/// The host's text for a chapter summary or the synopsis (#22). A chapter's edit also names the chapter's <see cref="LastRound"/> as the host read
/// it: a chapter a rebuild closed again with the same first round but other rounds is another chapter (<c>chapter_changed</c>).
/// </summary>
public sealed record CodexTextRequest(string? Text, int? LastRound = null);

/// <summary>
/// Payload of a <see cref="CodexEvents.CodexChanged"/> feed event: the host changed the Codex (#22, ADR-0030). It names what changed only when that is
/// public after the change: <see cref="Entry"/> (<c>card</c>, <c>chapter</c>, <c>synopsis</c>) with the card's <see cref="Name"/> or the chapter's
/// rounds (<see cref="FirstRound"/> to <see cref="LastRound"/>: its number shifts while a rebuild closes chapters again, its rounds do not). A change
/// to anything DM-only (a secret card, a DM-only note, a card made secret) carries only its time, as the feed is everyone's.
/// </summary>
public sealed record CodexChangedEvent(string? Entry, string? Name, int? FirstRound, int? LastRound, DateTimeOffset At);

/// <summary>The Codex's feed event (#22).</summary>
public static class CodexEvents
{
    public const string CodexChanged = "codex_changed";

    public const string Card = "card";
    public const string Chapter = "chapter";
    public const string Synopsis = "synopsis";
}

/// <summary>Error codes of the Codex (#22); the browser translates them (ADR-0009).</summary>
public static class CodexErrors
{
    /// <summary>A card's name is empty, longer than 60 code points, or a single stop word of the adventure language.</summary>
    public const string InvalidCardName = "invalid_card_name";

    /// <summary>A card's kind is not npc, place, item, faction or quest.</summary>
    public const string InvalidCardKind = "invalid_card_kind";

    /// <summary>A visibility is not public or dm_only.</summary>
    public const string InvalidVisibility = "invalid_visibility";

    /// <summary>A card's status is not active or retired.</summary>
    public const string InvalidCardStatus = "invalid_card_status";

    /// <summary>A card's description is longer than 600 code points.</summary>
    public const string DescriptionTooLong = "card_description_too_long";

    /// <summary>More than 8 aliases, or an alias with fewer than 3 letters, made of stop words only, or longer than 60 code points.</summary>
    public const string InvalidCardAlias = "invalid_card_alias";

    /// <summary>A name or alias is a player character's name or a whole word of one.</summary>
    public const string CardNameOfCharacter = "card_name_of_character";

    /// <summary>A name or alias is another card's name or alias (retired cards included).</summary>
    public const string CardNameTaken = "card_name_taken";

    /// <summary>A note is empty or longer than 400 code points.</summary>
    public const string InvalidNote = "invalid_note";

    /// <summary>A chapter summary is empty or longer than 3,000 code points.</summary>
    public const string InvalidSummary = "invalid_chapter_summary";

    /// <summary>A synopsis is empty or longer than 6,000 code points.</summary>
    public const string InvalidSynopsis = "invalid_synopsis";

    /// <summary>The card changed since the host loaded it (the edit names an older version): the edit would overwrite what changed.</summary>
    public const string CardChanged = "card_changed";

    /// <summary>The chapter of that first round ends with another round than the host read: a rebuild closed it again.</summary>
    public const string ChapterChanged = "chapter_changed";

    /// <summary>The adventure has no synopsis yet to edit: it gets its first when its first chapter closes.</summary>
    public const string NoSynopsis = "no_synopsis";

    /// <summary>The body lacks a field the edit needs.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>The API code for each code of <see cref="CardRules.HostCard"/>; any other is a bug.</summary>
    public static string ForCard(string code) => code switch
    {
        ArchivistDrops.CardName => InvalidCardName,
        ArchivistDrops.CardKind => InvalidCardKind,
        ArchivistDrops.CardVisibility => InvalidVisibility,
        // HostCard's only use of card_field: a status that is neither active nor retired.
        ArchivistDrops.CardField => InvalidCardStatus,
        ArchivistDrops.CardDescription => DescriptionTooLong,
        ArchivistDrops.CardAlias => InvalidCardAlias,
        ArchivistDrops.CardCharacter => CardNameOfCharacter,
        ArchivistDrops.CardExists => CardNameTaken,
        _ => throw new UnreachableException($"CardRules.HostCard gave the code {code}, which the Codex does not answer with."),
    };
}
