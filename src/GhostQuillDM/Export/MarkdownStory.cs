using System.Globalization;
using System.Text;

namespace GhostQuillDM.Export;

/// <summary>
/// The Markdown export (#26, ADR-0031): the story as the table read it, in the adventure language like the story itself. A title with genre, tone and
/// premise (players see all settings), the characters, then each round whose DM turn has started under its chapter's heading: its revealed actions
/// (and who held back), its rolls, and its DM turn (the newest done attempt, without tags). Nothing DM-only goes in, whatever <see cref="AdventureExport"/>
/// holds: no campaign bible, card, note, fact, thread, synopsis or chapter summary, no mechanical tag, no superseded or failed attempt, no OOC chat.
/// Player and DM text is written as the sanitized Markdown subset it already is, with raw HTML and heading marks at a line's start escaped, so it can
/// neither add markup nor break the story's own headings.
/// </summary>
public static class MarkdownStory
{
    /// <summary>The fixed words of the story, in one adventure language.</summary>
    private sealed record Words(string Characters, string Chapter, string Opening, string Round, string HoldsBack, string Rolled, string Success,
        string Failure);

    private static readonly Words English = new("Characters", "Chapter {0}", "Opening", "Round {0}", "{0} holds back.",
        "{0} rolled {1}: {2} {3} = {4} against {5}, {6}.", "success", "failure");

    private static readonly Words German = new("Charaktere", "Kapitel {0}", "Eröffnung", "Runde {0}", "{0} hält sich zurück.",
        "{0} würfelt auf {1}: {2} {3} = {4} gegen {5}, {6}.", "Erfolg", "Fehlschlag");

    public static string Render(AdventureExport export)
    {
        var words = export.Adventure.Language == "de" ? German : English;
        var story = new StringBuilder();
        void Paragraph(string text) => story.Append(text).Append("\n\n");

        var adventure = export.Adventure;
        Paragraph("# " + Inline(adventure.Title));
        var genreAndTone = string.Join(" · ", new[] { adventure.Genre, adventure.Tone }.Where(s => s.Length > 0).Select(Inline));
        if (genreAndTone.Length > 0)
        {
            Paragraph($"*{genreAndTone}*");
        }
        if (adventure.Premise.Trim().Length > 0)
        {
            Paragraph(Block(adventure.Premise));
        }
        if (export.Characters.Count > 0)
        {
            Paragraph("## " + words.Characters);
            Paragraph(string.Join("\n", export.Characters.Select(c =>
                $"- **{Inline(c.Name)}**{(c.Player is { } player ? $" ({Inline(player)})" : "")}{(c.Concept.Length > 0 ? ": " + Inline(c.Concept) : "")}")));
        }

        int? chapter = null;
        // A round is told once its DM turn has started: then everyone has read its actions. Before that they are their authors' alone.
        foreach (var round in export.Rounds.Where(r => r.Attempts.Count > 0))
        {
            if (ChapterOf(export.Memory.Chapters, round.Number) is { } number && number != chapter)
            {
                chapter = number;
                Paragraph("## " + Format(words.Chapter, number));
            }
            Paragraph("### " + (round.Number == 0 ? words.Opening : Format(words.Round, round.Number)));
            foreach (var action in round.Actions)
            {
                Paragraph(action.Kind == "holding_back"
                    ? $"*{Format(words.HoldsBack, Inline(action.CharacterName))}*"
                    : Quote($"**{Inline(action.CharacterName)}:** {Block(action.Text)}"));
            }
            foreach (var roll in round.Rolls)
            {
                Paragraph($"*{Format(words.Rolled, Inline(roll.CharacterName), Inline(roll.Attribute), roll.Die, Signed(roll.Modifier), roll.Total, roll.Difficulty,
                    roll.Success ? words.Success : words.Failure)}*");
            }
            // The round's DM turn is its newest done attempt (ADR-0014); one still being written or failed has nothing to tell yet.
            if (round.Attempts.LastOrDefault(a => a.Status == "done") is { } turn && turn.Text.Trim().Length > 0)
            {
                Paragraph(Block(turn.Text));
            }
        }
        return story.ToString().TrimEnd('\n') + "\n";
    }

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
    private static string Signed(int value) => value < 0 ? "\u2212" + (-value).ToString(CultureInfo.InvariantCulture) : "+" + value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The characters that could make a name or title markup: escaped with a backslash.</summary>
    private const string MarkupCharacters = "\\*_`[]<>#";

    /// <summary>A name or title inside the story's own markup: its Markdown characters are escaped, so it shows as written.</summary>
    internal static string Inline(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text.ReplaceLineEndings(" "))
        {
            if (MarkupCharacters.Contains(c, StringComparison.Ordinal))
            {
                escaped.Append('\\');
            }
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary>
    /// Player or DM text, written in the Markdown subset the story renders: kept as it is, except that raw HTML cannot start (<c>&lt;</c> is escaped)
    /// and a line cannot become a heading.
    /// </summary>
    internal static string Block(string text) =>
        string.Join("\n", text.Trim().ReplaceLineEndings("\n").Split('\n').Select(line =>
        {
            var escaped = line.Replace("<", "\\<", StringComparison.Ordinal);
            return escaped.TrimStart(' ').StartsWith('#') ? "\\" + escaped.TrimStart(' ') : escaped;
        }));

    /// <summary>Text as a block quote, every line of it.</summary>
    private static string Quote(string text) => string.Join("\n", text.Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));
}
