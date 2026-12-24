namespace GhostQuillDM.Turns;

/// <summary>
/// The section caps of the DM turn's prompt (spec §6 "Prompt assembly and budgets", ADR-0025), as shares of the input budget: the provider's
/// context size less the reply reserve, in characters by the calibrated estimate (<see cref="Llm.TokenEstimates"/>). A cap is a cap, not a
/// reservation: what a section does not need flows on to the recent rounds verbatim (and the compacted rounds' summaries), and only what they
/// leave to the campaign bible and the sheets beyond their caps (spec §6). Defaults chosen after docs/research/dm-memory.md's example budget for
/// 16k, with the bible and sheets at the size #9 gave them room for in an 8k context.
/// </summary>
public static class PromptBudget
{
    /// <summary>The campaign bible, before it may take leftover room (cut from its end with the marker).</summary>
    public const double BibleShare = 0.20;

    /// <summary>The synopsis of the story so far (#21; none before the first chapter closes), cut from its end with the marker.</summary>
    public const double SynopsisShare = 0.05;

    /// <summary>The character sheets and the NPC sheets together, shared equally, before they may take leftover room.</summary>
    public const double SheetsShare = 0.20;

    /// <summary>The open threads, whole threads oldest first.</summary>
    public const double ThreadsShare = 0.05;

    /// <summary>The compacted older rounds: the round summaries of the rounds before the verbatim ones, newest first.</summary>
    public const double SummariesShare = 0.10;

    /// <summary>The current scene (with the heading of the round's notes).</summary>
    public const double SceneShare = 0.04;

    /// <summary>The triggered entity cards, whole cards, most relevant first.</summary>
    public const double CardsShare = 0.12;

    /// <summary>
    /// The retrieved memories (#20, ADR-0026), whole memories in the order retrieval ranks them, less the round summaries the prompt shows elsewhere.
    /// </summary>
    public const double MemoriesShare = 0.08;

    /// <summary>
    /// The share of the public room (the budget less the fixed text at its longest, the sheets as players wrote them, the caps of the bible,
    /// threads and scene, the synopsis's when there is one, and the two newest rounds at their floors) this round's actions always get when they need it, shared equally:
    /// what the read limit promises each acting character, whatever the secret bible and the memory hold.
    /// </summary>
    public const double ActionsShare = 2.0 / 3;

    /// <summary>
    /// The most a past round's actions together take, as a share of the budget (not of the room, which changes every turn: the prefix must not), so
    /// their DM turns keep most of it. Where it would leave an action neither text nor marker, each of the round's actions gets its floor instead
    /// (<see cref="MinKeptPerPart"/> and the marker, #110).
    /// </summary>
    public const double PastActionsShare = 0.06;

    /// <summary>What a DM turn cut to its floor keeps beyond <see cref="MinKeptPerPart"/>, so whitespace trimmed at the cut cannot take it below.</summary>
    public const int CutMargin = 20;

    /// <summary>The bible takes leftover room in steps of this share of the budget, so its cut moves rarely and the prompt's prefix stays.</summary>
    public const double BibleStep = 0.05;

    /// <summary>The newest DM turns that always stay verbatim: the last full round and the one before it.</summary>
    public const int VerbatimRounds = 2;

    /// <summary>The newest notes a card shows.</summary>
    public const int NotesPerCard = 3;

    /// <summary>The least share of the budget that must stay for the rounds and this round's actions (#9).</summary>
    public const double MinRoomShare = 0.15;

    /// <summary>
    /// The least room, in characters, per acting character (and once more for the newest DM turn); below it a usable prompt cannot be built (#9).
    /// </summary>
    public const int MinRoomPerPart = 200;

    /// <summary>The least of its text an action or a verbatim DM turn must keep, unless it is shorter (#9).</summary>
    public const int MinKeptPerPart = 100;
}
