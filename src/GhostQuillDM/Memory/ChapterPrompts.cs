using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>A chapter summary as the Archivist writes it (#21): one field, so the JSON chat can check it.</summary>
public sealed record ChapterReply(string ChapterSummary);

/// <summary>The synopsis as the Archivist writes it (#21).</summary>
public sealed record SynopsisReply(string StorySynopsis);

/// <summary>The schemas of the chapter summary's and the synopsis's replies (snake_case, as the prompts describe them).</summary>
public static class ChapterSchema
{
    public static readonly JsonSchema Chapter = JsonSchema.Object(
        ("chapter_summary", JsonSchema.String("What happened in the chapter, as one short connected account.")));

    public static readonly JsonSchema Synopsis = JsonSchema.Object(
        ("story_synopsis", JsonSchema.String("The whole story so far in brief.")));
}

/// <summary>Source-generated JSON metadata for the chapter summary's and the synopsis's replies.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ChapterReply))]
[JsonSerializable(typeof(SynopsisReply))]
internal sealed partial class ChapterJsonContext : JsonSerializerContext;

/// <summary>A closed chapter's summary as the synopsis reads it: its number, rounds and text.</summary>
public sealed record ChapterText(int Number, int FirstRound, int LastRound, string Text);

/// <summary>
/// Everything a chapter close reads (#21, ADR-0027): the adventure language and provider, the utility model's context and calibration
/// (<see cref="ContextSize"/>, <see cref="CharsPerToken"/>), the chapter to close (<see cref="Number"/>, <see cref="FirstRound"/> to
/// <see cref="LastRound"/>, null when only the synopsis is refreshed) with its rounds' summaries, the summaries of the chapters before it (and of it,
/// once written) for the synopsis, the synopsis now and whether the host pinned it, and the lengths the summaries are asked for:
/// <see cref="ChapterLength"/> and <see cref="SynopsisLength"/>, what the DM's prompt holds of them (<see cref="DmPrompts.MemoryLengths"/>).
/// </summary>
public sealed record ChapterInput(long AdventureId, string Language, long? ProviderId, int ContextSize, double CharsPerToken, int Number, int FirstRound,
    int LastRound, IReadOnlyList<RoundSummary> Rounds, IReadOnlyList<ChapterText> Chapters, string? Synopsis, bool SynopsisPinned, int ChapterLength,
    int SynopsisLength);

/// <summary>
/// The prompts of a chapter close (#21, ADR-0027), from the templates of the adventure language (<c>chapter-system</c>, <c>chapter-user</c>,
/// <c>chapter-round</c>, <c>synopsis-system</c>, <c>synopsis-user</c>, <c>synopsis-previous</c>, <c>synopsis-chapter</c>). Deterministic. The
/// summaries they read are the Archivist's own (public) text, fenced as a record (<c>&lt;chapter&gt;</c>, <c>&lt;story&gt;</c>) with angle brackets
/// neutralised, as the DM's prompts fence memory.
/// </summary>
public static class ChapterPrompts
{
    /// <summary>The longest chapter summary stored, in code points: a longer reply is cut, with the marker.</summary>
    public const int MaxChapterSummary = 3000;

    /// <summary>The longest synopsis stored, in code points: a longer reply is cut, with the marker.</summary>
    public const int MaxSynopsis = 6000;

    /// <summary>The reply's token cap: as the Archivist's (room for a reasoning model to think), at most half the context.</summary>
    public static int MaxTokens(int contextSize) => ArchivistPrompts.MaxTokens(contextSize);

    /// <summary>
    /// The messages that ask for the summary of the chapter of <paramref name="input"/>, from its rounds' summaries. Only if they do not fit the
    /// utility model's context are they cut to equal shares, with the marker.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Chapter(ChapterInput input)
    {
        var language = input.Language;
        var system = PromptTemplates.Render(language, "chapter-system", Length(input.ChapterLength));
        var texts = input.Rounds.Select(r => DmPrompts.Unfenced(r.Text.Trim())).ToArray();
        var room = Room(input, system, ChapterUser(input, [.. input.Rounds.Select(r => r with { Text = "" })]), ChapterSchema.Chapter);
        texts = Within(language, texts, room - input.Rounds.Count);
        return
        [
            new ChatMessage("system", system),
            new ChatMessage("user", ChapterUser(input, [.. input.Rounds.Select((r, i) => r with { Text = texts[i] })])),
        ];
    }

    /// <summary>
    /// The messages that ask for the synopsis from every chapter summary of <paramref name="chapters"/> (oldest first). When they do not all fit
    /// the utility model's context, it is built from the synopsis before (<see cref="ChapterInput.Synopsis"/>) and the newest chapter summaries
    /// that fit beside it, so the story still reaches back to its start.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Synopsis(ChapterInput input, IReadOnlyList<ChapterText> chapters)
    {
        var language = input.Language;
        var system = PromptTemplates.Render(language, "synopsis-system", Length(input.SynopsisLength));
        var lines = chapters.Select(c => ChapterLine(language, c)).ToList();
        var room = Room(input, system, SynopsisUser(language, "", []), ChapterSchema.Synopsis);
        var previous = "";
        if (lines.Sum(l => DmPrompts.Length(l) + 1) > room && input.Synopsis is { Length: > 0 } before)
        {
            previous = PromptTemplates.Render(language, "synopsis-previous", new Dictionary<string, string> { ["synopsis"] = DmPrompts.Unfenced(before) })
                + "\n\n";
            // The newest chapters that fit beside the synopsis before, and at least the newest one.
            var left = room - DmPrompts.Length(previous);
            var kept = new List<string>();
            foreach (var line in lines.AsEnumerable().Reverse())
            {
                if (kept.Count > 0 && DmPrompts.Length(line) + 1 > left)
                {
                    break;
                }
                left -= DmPrompts.Length(line) + 1;
                kept.Insert(0, line);
            }
            lines = kept;
        }
        var texts = Within(language, [.. lines], room - DmPrompts.Length(previous) - lines.Count);
        return
        [
            new ChatMessage("system", system),
            new ChatMessage("user", SynopsisUser(language, previous, texts)),
        ];
    }

    /// <summary>
    /// The synopsis's reply cap, tied to the length it is asked for: twice that in tokens, by the utility model's calibration, and room for a
    /// reasoning model to think (2,048 tokens), at most <see cref="MaxTokens"/>.
    /// </summary>
    public static int SynopsisMaxTokens(ChapterInput input) =>
        Math.Min(MaxTokens(input.ContextSize), (int)Math.Ceiling(2.0 * input.SynopsisLength / input.CharsPerToken) + 2048);

    /// <summary>
    /// The synopsis's request once more, after <paramref name="reply"/> came out <paramref name="length"/> characters long, more than the DM's prompt
    /// holds: the reply as the model's answer, then the request to write it again within <see cref="ChapterInput.SynopsisLength"/>
    /// (<c>synopsis-shorter</c>).
    /// </summary>
    public static IReadOnlyList<ChatMessage> Shorter(ChapterInput input, IReadOnlyList<ChatMessage> messages, SynopsisReply reply, int length) =>
    [
        .. messages,
        new ChatMessage("assistant", JsonSerializer.Serialize(reply, ChapterJsonContext.Default.SynopsisReply)),
        new ChatMessage("user", PromptTemplates.Render(input.Language, "synopsis-shorter", new Dictionary<string, string>
        {
            ["length"] = length.ToString(CultureInfo.InvariantCulture),
            ["limit"] = input.SynopsisLength.ToString(CultureInfo.InvariantCulture),
        })),
    ];

    /// <summary>Model text as it is stored: cleaned as the Archivist's (<see cref="ArchivistRules.Clean"/>) and cut to <paramref name="most"/> code points.</summary>
    public static string Stored(string language, string text, int most) =>
        DmPrompts.CutEnd(ArchivistRules.Clean(text, multiline: true), most, PromptTemplates.Text(language, "cut-marker")).Trim();

    private static Dictionary<string, string> Length(int length) => new() { ["length"] = length.ToString(CultureInfo.InvariantCulture) };

    /// <summary>The characters left for the record's texts: the utility budget less the system message with its schema, the empty user message and both messages' overhead.</summary>
    private static int Room(ChapterInput input, string system, string emptyUser, JsonSchema schema)
    {
        var budget = (int)Math.Floor(Math.Max(0, input.ContextSize - MaxTokens(input.ContextSize)) * input.CharsPerToken);
        return budget - DmPrompts.Length(LlmGateway.WithSchema([new ChatMessage("system", system)], schema, input.Language)[0].Content)
            - DmPrompts.Length(emptyUser) - (2 * (int)Math.Ceiling(DmPrompts.MessageOverheadTokens * input.CharsPerToken));
    }

    /// <summary>The texts as they are, or, if together they pass <paramref name="room"/>, cut to equal shares (a short one's share going to the others) with the marker.</summary>
    private static string[] Within(string language, string[] texts, int room)
    {
        var lengths = texts.Select(DmPrompts.Length).ToArray();
        if (lengths.Sum() <= room)
        {
            return texts;
        }
        var marker = PromptTemplates.Text(language, "cut-marker");
        var limits = DmPrompts.Shares(lengths, Math.Max(room, DmPrompts.MinKeptPerPart * Math.Max(1, texts.Length)));
        return [.. texts.Select((text, i) => DmPrompts.CutEnd(text, limits[i], marker))];
    }

    private static string ChapterUser(ChapterInput input, IReadOnlyList<RoundSummary> rounds) =>
        PromptTemplates.Render(input.Language, "chapter-user", new Dictionary<string, string>
        {
            ["number"] = input.Number.ToString(CultureInfo.InvariantCulture),
            ["first"] = input.FirstRound.ToString(CultureInfo.InvariantCulture),
            ["last"] = input.LastRound.ToString(CultureInfo.InvariantCulture),
            ["rounds"] = string.Join("\n", rounds.Select(r => PromptTemplates.Render(input.Language, "chapter-round", new Dictionary<string, string>
            {
                ["round"] = r.Round.ToString(CultureInfo.InvariantCulture),
                ["text"] = r.Text,
            }))),
        });

    private static string ChapterLine(string language, ChapterText chapter) => PromptTemplates.Render(language, "synopsis-chapter", new Dictionary<string, string>
    {
        ["number"] = chapter.Number.ToString(CultureInfo.InvariantCulture),
        ["first"] = chapter.FirstRound.ToString(CultureInfo.InvariantCulture),
        ["last"] = chapter.LastRound.ToString(CultureInfo.InvariantCulture),
        ["text"] = DmPrompts.Unfenced(chapter.Text.Trim()),
    });

    private static string SynopsisUser(string language, string previous, IReadOnlyList<string> lines) =>
        PromptTemplates.Render(language, "synopsis-user", new Dictionary<string, string>
        {
            ["previous"] = previous,
            ["chapters"] = string.Join("\n", lines),
        });
}
