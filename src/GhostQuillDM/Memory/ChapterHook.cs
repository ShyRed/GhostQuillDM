using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Memory;

/// <summary>
/// The "chapters" turn-final hook (#21, spec §6 Chapters, ADR-0027): every final round gets a job, which runs after the Archivist's job of its round
/// (<see cref="After"/>), so a chapter closes only once its rounds are archived, and after the chapters jobs of the rounds before it. It decides in
/// its transaction whether the round closes the open chapter (<see cref="ChapterStore.DecideAsync"/>); most rounds do not, and the job is done at
/// once. A round that does starts a memory pass (<see cref="Archivist.StartPass"/>: it gives way to DM turns, a DM turn reading memory waits for it,
/// a stopped one is set aside) on the utility model: a JSON chat writes the chapter summary from its rounds' summaries (purpose
/// <c>chapter_summary</c>), then another refreshes the synopsis from every chapter summary (<c>synopsis</c>); both are stored with the job's done
/// mark, so the DM's prompt sees them change at once. A failure is retried like any hook's job, and an admin sees one given up.
/// </summary>
public sealed class ChapterHook(
    ChapterStore store,
    SettingsStore settings,
    Archivist archivist,
    ProviderStore providers,
    LlmGateway llm,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    ILogger<ChapterHook> logger) : ITurnFinalHook
{
    public const string HookName = "chapters";

    public string Name => HookName;

    public string? After => Archivist.HookName;

    public async Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct)
    {
        var fallback = await settings.GetChapterFallbackRoundsAsync(ct);
        if (await ChapterStore.DecideAsync(job.Connection, job.Transaction, turn.AdventureId, turn.Round, fallback, ct) is not { } decision)
        {
            return TurnFinalResult.Done;
        }
        return await archivist.StartPass(turn, job, "chapter close", Produce(turn, decision));
    }

    /// <summary>The close: the chapter summary, then the synopsis, or the error code it failed with.</summary>
    private MemoryPass Produce(TurnFinal turn, ChapterDecision decision) => async (giveWay, cancel) =>
    {
        if (await store.ReadInputAsync(turn.AdventureId, decision, cancel) is not { } input)
        {
            return (null, ErrorCodes.NotFound);
        }
        var chapters = input.Chapters.ToList();
        var summary = "";
        var asks = (decision.Close is not null && input.Rounds.Count > 0) || (decision.RefreshSynopsis && chapters.Count > 0);
        LlmTarget? target = null;
        if (asks && (input.ProviderId is not { } providerId || (target = await providers.GetUtilityTargetAsync(providerId, cancel)) is null))
        {
            return (null, TurnErrors.NoProvider);
        }
        if (decision.Close is { } close && input.Rounds.Count > 0)
        {
            await giveWay(cancel);
            var reply = await llm.ChatJsonAsync(target!, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.ChapterSummary, turn.AdventureId, turn.Round),
                input.Language, ChapterPrompts.Chapter(input), ChapterSchema.Chapter, ChapterJsonContext.Default.ChapterReply,
                ChapterPrompts.MaxTokens(input.ContextSize), options.Value.LlmCallTimeout, cancel);
            summary = ChapterPrompts.Stored(input.Language, reply.Value.ChapterSummary, ChapterPrompts.MaxChapterSummary);
            if (summary.Length == 0)
            {
                return (null, MemoryErrors.ChapterInvalid);
            }
            chapters.Add(new ChapterText(input.Number, close.FirstRound, close.LastRound, summary));
        }
        // Without a new chapter summary there is nothing new for the synopsis, unless only it is to be refreshed (a pinned chapter a rebuild kept).
        string? synopsis = null;
        if (decision.RefreshSynopsis && chapters.Count > 0 && (summary.Length > 0 || decision.Close is null))
        {
            await giveWay(cancel);
            var messages = ChapterPrompts.Synopsis(input, chapters);
            var reply = await llm.ChatJsonAsync(target!, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Synopsis, turn.AdventureId, turn.Round),
                input.Language, messages, ChapterSchema.Synopsis, ChapterJsonContext.Default.SynopsisReply, ChapterPrompts.SynopsisMaxTokens(input),
                options.Value.LlmCallTimeout, cancel);
            synopsis = ChapterPrompts.Stored(input.Language, reply.Value.StorySynopsis, ChapterPrompts.MaxSynopsis);
            if (DmPrompts.Length(synopsis) > input.SynopsisLength)
            {
                // Longer than the DM's prompt holds: asked once more for a shorter one. One still too long is stored all the same (the Codex reads it
                // whole); the prompt keeps its end, where the story stands now.
                await giveWay(cancel);
                var shorter = await llm.ChatJsonAsync(target!, LlmJobPriority.Background,
                    new LlmCallInfo(LlmPurposes.Synopsis, turn.AdventureId, turn.Round, Retry: true), input.Language,
                    ChapterPrompts.Shorter(input, messages, reply.Value, DmPrompts.Length(synopsis)), ChapterSchema.Synopsis,
                    ChapterJsonContext.Default.SynopsisReply, ChapterPrompts.SynopsisMaxTokens(input), options.Value.LlmCallTimeout, cancel);
                if (ChapterPrompts.Stored(input.Language, shorter.Value.StorySynopsis, ChapterPrompts.MaxSynopsis) is { Length: > 0 } again)
                {
                    synopsis = again;
                }
            }
            if (synopsis.Length == 0)
            {
                return (null, MemoryErrors.SynopsisInvalid);
            }
        }
        logger.LogInformation("Round {Round} of adventure {Adventure} {What}.", turn.Round, turn.AdventureId,
            decision.Close is { } closed ? $"closes the chapter from round {closed.FirstRound} ({closed.ClosedBy})" : "refreshes the synopsis");
        var count = chapters.Count;
        var summarized = input.Rounds.Count;
        return ((connection, transaction) => ChapterStore.ApplyAsync(connection, transaction, turn.AdventureId, decision, summary, summarized, synopsis, count,
            clock.GetUtcNow()), null);
    };
}
