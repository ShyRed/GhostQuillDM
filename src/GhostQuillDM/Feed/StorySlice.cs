using System.Text.Json;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Feed;

/// <summary>Which rounds a story slice holds (<c>GET /api/adventures/{id}/story</c>, ADR-0032). Exactly one of the three forms.</summary>
public abstract record StoryRange
{
    private StoryRange() { }

    /// <summary>
    /// The newest <paramref name="Rounds"/> rounds, or all from the reader's first unread one on if those are more, up to <paramref name="Unread"/>
    /// (0: whatever they have read), with the newest OOC messages: what the playing page opens with.
    /// </summary>
    public sealed record Last(int Rounds, int Unread = 0) : StoryRange;

    /// <summary>The <paramref name="Count"/> rounds before round <paramref name="Round"/>.</summary>
    public sealed record Before(int Round, int Count) : StoryRange;

    /// <summary>The chapter that holds round <paramref name="Round"/>, or the part of it that does when it is long.</summary>
    public sealed record ChapterOf(int Round) : StoryRange;
}

/// <summary>A stored feed event in a slice: its id, its SSE event name and its payload as stored (ADR-0013).</summary>
public sealed record StoryEvent(long Id, string Type, JsonElement Data);

/// <summary>
/// A run of rounds in the story's contents. The runs follow each other without a gap from round 0 to the newest round told, so every round is in
/// exactly one. <see cref="Closed"/> chapters have their Codex number; the open chapter comes last, numbered after them. An unclosed run
/// between closed chapters (a rebuild is closing them again, ADR-0027) has no number.
/// </summary>
public sealed record StoryChapter(int? Number, int FirstRound, int LastRound, bool Closed);

/// <summary>OOC messages, oldest first; <see cref="More"/> when there are older ones.</summary>
public sealed record OocPage(List<StoryEvent> Messages, bool More);

/// <summary>
/// A slice of an adventure's story (ADR-0032): the stored feed events of rounds <see cref="FirstRound"/> to <see cref="LastRound"/>, in the order to
/// show them, without the OOC chat and without what a later attempt overtook. That is the order of their ids, except that a new version of the
/// opening stands where the opening stood (<see cref="StorySlices.Current"/>). <see cref="NewestRound"/> is the newest round
/// told: the newest whose DM turn has started, or 0. <see cref="Through"/> is the adventure's newest feed event in the same snapshot: a stream
/// opened with <c>?after=</c> it goes on from exactly here. <see cref="Ooc"/> only for <see cref="StoryRange.Last"/>.
/// <see cref="Read"/> is how far whoever asks has read, and nobody else's position; missing when nothing is known, and for <see cref="StoryRange.Before"/>.
/// </summary>
public sealed record StorySlice(int FirstRound, int LastRound, int NewestRound, List<StoryChapter> Chapters, List<StoryEvent> Events, long Through,
    OocPage? Ooc = null, StoryRead? Read = null);

/// <summary>The rules of a story slice, free of the database: its limits, the story's contents, and which events of a round still count.</summary>
public static class StorySlices
{
    /// <summary>The most rounds <c>last</c>, <c>unread</c> and <c>count</c> may ask for, and the most an unclosed chapter answers with at a time.</summary>
    public const int MaxRounds = 10;

    /// <summary>
    /// The most rounds of a closed chapter in one answer: the highest chapter fallback, so nearly every chapter comes whole. Only one that
    /// closed late (a given-up job, rounds played before there were chapters) is longer.
    /// </summary>
    public const int MaxChapterRounds = Data.SettingsStore.ChapterFallbackRoundsLimit;

    /// <summary>OOC messages in one answer.</summary>
    public const int OocMessages = 50;

    /// <summary>The story's contents from the <paramref name="closed"/> chapters (oldest first) and the newest round told.</summary>
    public static List<StoryChapter> Contents(IEnumerable<(int First, int Last)> closed, int newest)
    {
        var contents = new List<StoryChapter>();
        var next = 0;
        var number = 0;
        foreach (var (first, last) in closed)
        {
            if (first > next)
            {
                contents.Add(new StoryChapter(null, next, first - 1, false));
            }
            contents.Add(new StoryChapter(++number, first, last, true));
            next = last + 1;
        }
        if (next <= newest)
        {
            contents.Add(new StoryChapter(number + 1, next, newest, false));
        }
        return contents;
    }

    /// <summary>
    /// The rounds of <paramref name="chapter"/> to answer with for round <paramref name="round"/>: all of them, or, when they are too many, the part
    /// holding the round. The parts are counted from the chapter's first round, so asking for the round after a part gives the next part,
    /// without an overlap.
    /// </summary>
    public static (int First, int Last) PartOf(StoryChapter chapter, int round)
    {
        var size = chapter.Closed ? MaxChapterRounds : MaxRounds;
        var first = chapter.FirstRound + (round - chapter.FirstRound) / size * size;
        return (first, Math.Min(first + size - 1, chapter.LastRound));
    }

    /// <summary>
    /// The events without what a later attempt overtook, so superseded and failed attempts are never sent, while the rounds read as after a full
    /// replay. Of each round's attempts it keeps:
    /// <list type="bullet">
    /// <item>the newest finished DM turn;</item>
    /// <item>the first <c>dm_turn_started</c>, where the round begins, and the newest one if it reveals something else (a check may read
    /// differently once the host retries);</item>
    /// <item>where the round is now, when its newest event is a failure, an automatic retry or a regeneration: the page must say so. Not
    /// once the turn is final, when nothing is under way any more.</item>
    /// </list>
    /// Every other event stays. A later round keeps its place among the lines around it by its <c>dm_turn_started</c>. The opening has none, so its
    /// newest turn takes the place of its first attempt: a join before the host rewrote the opening stays below it. Dropping again after more events came gives the same as dropping once from all of them.
    /// </summary>
    public static List<StoryEvent> Current(IReadOnlyList<StoryEvent> events)
    {
        var keep = new HashSet<long>();
        var places = new Dictionary<long, StoryEvent>();
        foreach (var round in events.Where(e => IsAttempt(e.Type)).GroupBy(e => Round(e.Data)))
        {
            var newest = round.Last();
            if (IsUnsettled(newest.Type) && !events.Any(e => e.Type == TurnEventTypes.DmTurnFinal && Round(e.Data) == round.Key))
            {
                keep.Add(newest.Id);
            }
            var turn = round.LastOrDefault(e => e.Type == TurnEventTypes.DmTurn);
            if (turn is not null)
            {
                keep.Add(turn.Id);
            }
            if (round.FirstOrDefault(e => e.Type == TurnEventTypes.DmTurnStarted) is { } first)
            {
                keep.Add(first.Id);
                var last = round.Last(e => e.Type == TurnEventTypes.DmTurnStarted);
                if (!Same(first.Data, last.Data, "actions") || !Same(first.Data, last.Data, "checks"))
                {
                    keep.Add(last.Id);
                }
            }
            else if (turn is not null && Opened(events, round.Key) is { } opened && opened.Id != turn.Id)
            {
                keep.Remove(turn.Id);
                places[opened.Id] = turn;
            }
        }
        var current = new List<StoryEvent>();
        foreach (var e in events)
        {
            if (places.TryGetValue(e.Id, out var moved))
            {
                current.Add(moved);
            }
            else if (!IsAttempt(e.Type) || keep.Contains(e.Id))
            {
                current.Add(e);
            }
        }
        return current;
    }

    /// <summary>
    /// The first attempt at a round without a <c>dm_turn_started</c>, since the last start that failed: the line saying so ends what the screen showed
    /// of that start's opening, and the next start's comes below it.
    /// </summary>
    private static StoryEvent? Opened(IReadOnlyList<StoryEvent> events, int round)
    {
        StoryEvent? opened = null;
        foreach (var e in events)
        {
            if (e.Type == TurnEventTypes.AdventureState && e.Data.GetProperty("state").GetString() == "setup")
            {
                opened = null;
            }
            else if (opened is null && IsAttempt(e.Type) && Round(e.Data) == round)
            {
                opened = e;
            }
        }
        return opened;
    }

    /// <summary>Whether the event says how far an attempt at a round's DM turn is.</summary>
    private static bool IsAttempt(string type) => type is TurnEventTypes.DmTurnStarted or TurnEventTypes.DmTurn || IsUnsettled(type);

    private static bool IsUnsettled(string type) =>
        type is TurnEventTypes.DmTurnFailed or TurnEventTypes.DmTurnRetrying or TurnEventTypes.DmTurnRegenerating;

    private static int Round(JsonElement data) => data.GetProperty("round").GetInt32();

    private static bool Same(JsonElement a, JsonElement b, string property) =>
        (a.TryGetProperty(property, out var inA), b.TryGetProperty(property, out var inB)) switch
        {
            (true, true) => JsonElement.DeepEquals(inA, inB),
            (false, false) => true,
            _ => false,
        };
}
