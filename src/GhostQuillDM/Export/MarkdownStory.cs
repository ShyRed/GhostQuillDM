using System.Globalization;
using System.Text;
using System.Text.Json;
using GhostQuillDM.Characters;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Export;

/// <summary>
/// The Markdown export (#26, ADR-0031): the story as the table read it, in the adventure language like the story itself. A title with genre, tone and
/// premise (players see all settings), the characters, then each round with something to tell under its chapter's heading: the story's lines of the
/// cast and the Codex that happened before it (as the app's story shows them, spec §8), its revealed actions (and who held back), its rolls and its
/// DM turn (the newest done attempt, without tags). Nothing DM-only goes in, whatever <see cref="AdventureExport"/> holds: no campaign bible, card,
/// note, fact, thread, synopsis or chapter summary, no mechanical tag, no superseded or failed attempt, no OOC chat. All player, DM and host text
/// goes through <see cref="SubsetMarkdown"/>: the app's Markdown subset stays, everything else is text, so nothing in it can add markup or break the
/// story's own headings.
/// </summary>
public static class MarkdownStory
{
    /// <summary>The fixed words of the story, in one adventure language; the story's lines word it as the app's story does (<c>story.*</c>).</summary>
    private sealed record Words(string Characters, string Chapter, string Opening, string Round, string HoldsBack, string Rolled, string Success,
        string Failure, string PlayerJoined, string PlayerLeft, string PlayerKicked, string PlayerDeleted, string CharacterJoined,
        string CharacterReplaces, string CharacterNpc, string CharacterWrittenOut, string CharacterDied, string CodexCard, string CodexChapter,
        string CodexChapterOfOneRound, string CodexSynopsis, string CodexChanged);

    private static readonly Words English = new("Characters", "Chapter {0}", "Opening", "Round {0}", "{0} holds back.",
        "{0} rolled {1}: {2} {3} = {4} against {5}, {6}.", "success", "failure",
        "{0} joined the adventure.", "{0} left the adventure.", "{0} was kicked out of the adventure.", "{0} is no longer on this server.",
        "{0} joins the party, played by {1}.", "{0} joins the party, played by {1}, in place of {2}.", "{0} stays in the story as an NPC.",
        "{0} is written out of the story.", "{0} has died.", "The host updated {0} in the Codex.",
        "The host rewrote the chapter of rounds {0}–{1} in the Codex.", "The host rewrote the chapter of round {0} in the Codex.",
        "The host rewrote the synopsis in the Codex.", "The host updated the Codex.");

    private static readonly Words German = new("Charaktere", "Kapitel {0}", "Eröffnung", "Runde {0}", "{0} hält sich zurück.",
        "{0} würfelt auf {1}: {2} {3} = {4} gegen {5}, {6}.", "Erfolg", "Fehlschlag",
        "{0} ist dem Abenteuer beigetreten.", "{0} hat das Abenteuer verlassen.", "{0} wurde aus dem Abenteuer geworfen.",
        "{0} ist nicht mehr auf diesem Server.", "{0} stößt zur Gruppe, gespielt von {1}.", "{0} stößt zur Gruppe, gespielt von {1}, an Stelle von {2}.",
        "{0} bleibt als Nichtspielercharakter (NSC) in der Geschichte.", "{0} wird aus der Geschichte geschrieben.", "{0} ist gestorben.",
        "Der Host hat {0} im Kodex überarbeitet.", "Der Host hat das Kapitel der Runden {0}–{1} im Kodex neu geschrieben.",
        "Der Host hat das Kapitel der Runde {0} im Kodex neu geschrieben.", "Der Host hat die Synopsis im Kodex neu geschrieben.", "Der Host hat den Kodex überarbeitet.");

    private const string HoldingBack = "holding_back";
    private const string Done = "done";

    public static string Render(AdventureExport export)
    {
        var words = export.Adventure.Language == "de" ? German : English;
        var story = new StringBuilder();
        void Paragraph(string text) => story.Append(text).Append("\n\n");

        var adventure = export.Adventure;
        Paragraph("# " + SubsetMarkdown.Escape(adventure.Title));
        var genreAndTone = string.Join(" · ", new[] { adventure.Genre, adventure.Tone }.Where(s => s.Length > 0).Select(SubsetMarkdown.Escape));
        if (genreAndTone.Length > 0)
        {
            Paragraph($"*{genreAndTone}*");
        }
        if (adventure.Premise.Trim().Length > 0)
        {
            Paragraph(SubsetMarkdown.Render(adventure.Premise));
        }
        if (export.Characters.Count > 0)
        {
            Paragraph("## " + words.Characters);
            Paragraph(string.Join("\n", export.Characters.Select(c =>
                $"- **{SubsetMarkdown.Escape(c.Name)}**{(c.Player is { } player ? $" ({SubsetMarkdown.Escape(player)})" : "")}"
                + (c.Concept.Length > 0 ? ": " + SubsetMarkdown.Escape(c.Concept) : ""))));
        }

        var lines = StoryLines(export.Feed, words);
        int? chapter = null;
        foreach (var round in export.Rounds)
        {
            // A round is told once its DM turn has started: then everyone has read its actions, which are their authors' alone before. A round
            // with neither an action nor a written turn (an opening still written, or one that failed) has nothing to tell yet.
            var turn = round.Attempts.LastOrDefault(a => a.Status == Done && a.Text.Trim().Length > 0);
            if (round.Attempts.Count == 0 || (round.Actions.Count == 0 && turn is null))
            {
                continue;
            }
            if (ChapterOf(export.Memory.Chapters, round.Number) is { } number && number != chapter)
            {
                chapter = number;
                Paragraph("## " + Format(words.Chapter, number));
            }
            Paragraph("### " + (round.Number == 0 ? words.Opening : Format(words.Round, round.Number)));
            if (lines.Remove(round.Number, out var before))
            {
                before.ForEach(line => Paragraph($"*{line}*"));
            }
            foreach (var action in round.Actions)
            {
                Paragraph(action.Kind == HoldingBack
                    ? $"*{Format(words.HoldsBack, SubsetMarkdown.Escape(action.CharacterName))}*"
                    : SubsetMarkdown.RenderQuoted($"**{SubsetMarkdown.Escape(action.CharacterName)}:**", action.Text));
            }
            foreach (var roll in round.Rolls)
            {
                Paragraph($"*{Format(words.Rolled, SubsetMarkdown.Escape(roll.CharacterName), SubsetMarkdown.Escape(roll.Attribute), roll.Die,
                    Signed(roll.Modifier), roll.Total, roll.Difficulty, roll.Success ? words.Success : words.Failure)}*");
            }
            if (turn is not null)
            {
                Paragraph(SubsetMarkdown.Render(turn.Text));
            }
        }
        // What happened after the newest round told (in the player phase under way, or in Setup) closes the story.
        foreach (var line in lines.OrderBy(l => l.Key).SelectMany(l => l.Value))
        {
            Paragraph($"*{line}*");
        }
        return story.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>
    /// The story's public lines of the cast (joins, leaves, kicks, NPC switches, deaths) and of the host's Codex edits, each with the round it
    /// happened before: the feed is in order, and what happened after round <c>n</c>'s DM turn started (the opening's for round 0) belongs to the
    /// player phase of round <c>n + 1</c>. The payloads name only what is public (ADR-0030: an edit of a secret has no name).
    /// </summary>
    private static Dictionary<int, List<string>> StoryLines(List<ExportFeedEvent> feed, Words words)
    {
        var lines = new Dictionary<int, List<string>>();
        var next = 0;
        foreach (var e in feed)
        {
            if (e.Type is TurnEventTypes.DmTurnStarted or TurnEventTypes.DmTurn && Number(e.Data, "round") is { } round)
            {
                next = Math.Max(next, round + 1);
            }
            else if (Line(e, words) is { } line)
            {
                if (!lines.TryGetValue(next, out var list))
                {
                    lines[next] = list = [];
                }
                list.Add(line);
            }
        }
        return lines;
    }

    /// <summary>The story's line for one feed event, as the app's story words it; null for every event that has none.</summary>
    private static string? Line(ExportFeedEvent e, Words words)
    {
        string Name(string property) => SubsetMarkdown.Escape(Text(e.Data, property) ?? "");
        string Status(string name) => Format(Text(e.Data, "status") == CharacterStatuses.Npc ? words.CharacterNpc : words.CharacterWrittenOut, name);
        string Chapter(int first, int last) => Format(first == last ? words.CodexChapterOfOneRound : words.CodexChapter, first, last);
        switch (e.Type)
        {
            case CastEventTypes.PlayerJoined:
                return Format(words.PlayerJoined, Name("username"));
            case CastEventTypes.PlayerLeft:
                var who = Format(Flag(e.Data, "deleted") ? words.PlayerDeleted : Flag(e.Data, "kicked") ? words.PlayerKicked : words.PlayerLeft, Name("username"));
                return Text(e.Data, "characterName") is null ? who : $"{who} {Status(Name("characterName"))}";
            case CastEventTypes.CharacterJoined:
                return Text(e.Data, "replaces") is null
                    ? Format(words.CharacterJoined, Name("name"), Name("player"))
                    : Format(words.CharacterReplaces, Name("name"), Name("player"), Name("replaces"));
            case CastEventTypes.CharacterStatus:
                return Status(Name("name"));
            case CastEventTypes.CharacterDied:
                return Format(words.CharacterDied, Name("name"));
            case CodexEvents.CodexChanged:
                return Text(e.Data, "entry") switch
                {
                    CodexEvents.Card => Format(words.CodexCard, Name("name")),
                    CodexEvents.Chapter => Chapter(Number(e.Data, "firstRound") ?? 0, Number(e.Data, "lastRound") ?? 0),
                    CodexEvents.Synopsis => words.CodexSynopsis,
                    _ => words.CodexChanged,
                };
            default:
                return null;
        }
    }

    private static string? Text(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static bool Flag(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The chapter round <paramref name="round"/> belongs to: the closed chapter holding it, the open chapter after the newest closed one, or none
    /// for a round between closed chapters (a rebuild closing them again), which then goes on under the heading before it.
    /// </summary>
    private static int? ChapterOf(List<ExportChapter> chapters, int round)
    {
        if (chapters.Find(c => c.FirstRound <= round && round <= c.LastRound) is { } closed)
        {
            return closed.Number;
        }
        return chapters.TrueForAll(c => c.LastRound < round) ? chapters.Count + 1 : null;
    }

    private static string Format(string pattern, params object[] values) => string.Format(CultureInfo.InvariantCulture, pattern, values);

    /// <summary>A modifier with its sign, zero included (+0), and a real minus sign, as the story shows it.</summary>
    private static string Signed(int value) =>
        value < 0 ? "\u2212" + (-value).ToString(CultureInfo.InvariantCulture) : "+" + value.ToString(CultureInfo.InvariantCulture);
}
