using GhostQuillDM.Adventures;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>
/// The host's chapter control (#21, ADR-0027): the open chapter, and "end chapter". For the host only: players get <c>not_host</c>, everyone else
/// NotFound. Ending is a command of the adventure, so it is ordered with the commands that make turns final: the chapter closes with the next round to
/// become final after it (<see cref="ChapterStore.EndAsync"/>), never with one decided before.
/// </summary>
public sealed class ChapterService(ChapterStore store, AdventureStore adventures, AdventureCommandQueue queue, TimeProvider clock)
{
    /// <summary>The open chapter, for the host.</summary>
    public async Task<Outcome<ChapterStatus>> GetAsync(long userId, long id, CancellationToken ct = default)
    {
        var host = await RequireHostAsync(userId, id, ct);
        return host.Failure != Failure.None ? host : Outcome<ChapterStatus>.Ok(await store.StatusAsync(id, ct));
    }

    /// <summary>
    /// The host ends the open chapter: refused in Setup (<c>not_started</c>), once the adventure is finished (<c>adventure_finished</c>) and while the open
    /// chapter has no final round yet (<c>chapter_just_started</c>, so a chapter never ends with a single round by a redundant click). Answers with
    /// the open chapter, which then names the round it ends with.
    /// </summary>
    public Task<Outcome<ChapterStatus>> EndAsync(long userId, long id, CancellationToken ct = default) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            var (result, status) = await store.EndAsync(id, clock.GetUtcNow());
            return result switch
            {
                ChapterStore.EndResult.Done => Outcome<ChapterStatus>.Ok(status!),
                ChapterStore.EndResult.NotStarted => Outcome<ChapterStatus>.Fail(Failure.Conflict, TurnErrors.NotStarted),
                ChapterStore.EndResult.Finished => Outcome<ChapterStatus>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished),
                ChapterStore.EndResult.JustStarted => Outcome<ChapterStatus>.Fail(Failure.Conflict, MemoryErrors.ChapterJustStarted),
                _ => Outcome<ChapterStatus>.NotFound(),
            };
        }, ct);

    private async Task<Outcome<ChapterStatus>> RequireHostAsync(long userId, long id, CancellationToken ct = default) =>
        await adventures.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => new Outcome<ChapterStatus>(),
            AdventureRole.Player => Outcome<ChapterStatus>.NotHost(),
            _ => Outcome<ChapterStatus>.NotFound(),
        };
}
