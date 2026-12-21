using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GhostQuillDM.Export;

/// <summary>
/// Player, DM and host text for the Markdown story (#26, ADR-0031), as the app shows it: read by the browser's own parser (<c>wwwroot/js/markdown.js</c>,
/// spec §8: paragraphs with their line breaks, <c>**bold**</c> and <c>__bold__</c>, <c>*italic*</c> and <c>_italic_</c>, bulleted and numbered
/// lists, <c>&gt;</c> quotes up to 8 deep) and written again as CommonMark that renders exactly that. Everything else is text: every character that
/// could start other markup is backslash-escaped (any ASCII punctuation may be, in CommonMark), so no viewer makes raw HTML, an image, a link (an
/// autolink of GitHub's too), a heading, a rule, a table, a code block or a code span of it, and a fence that never closes swallows nothing.
/// </summary>
public static partial class SubsetMarkdown
{
    private const int MaxQuoteDepth = 8;

    /// <summary>
    /// Characters escaped wherever they stand: they start inline markup other than the subset's, or escape it, in CommonMark or in the viewers'
    /// extensions (<c>~</c> strikethrough and subscript, <c>=</c> highlight, <c>^</c> superscript, <c>$</c> math, <c>@</c> an email's autolink).
    /// </summary>
    private const string AlwaysEscaped = "\\`*_[]<~|@$^=";

    /// <summary>Characters escaped where they are doubled: <c>++</c> marks an insertion, <c>%%</c> an Obsidian comment that hides its text.</summary>
    private const string EscapedWhenDoubled = "+%";

    /// <summary>The ASCII punctuation CommonMark lets a backslash escape: one of them at a line's start is escaped, so no block can begin.</summary>
    private const string AsciiPunctuation = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

    [GeneratedRegex("^ {0,3}> ?")]
    private static partial Regex QuoteMarker();

    [GeneratedRegex("^ {0,3}[-*+][ \t]+")]
    private static partial Regex BulletMarker();

    [GeneratedRegex("^ {0,3}[0-9]{1,9}[.)][ \t]+")]
    private static partial Regex OrderedMarker();

    [GeneratedRegex("^[ \t]+\\S")]
    private static partial Regex Continued();

    [GeneratedRegex("^&(#[0-9]{1,7}|#[xX][0-9a-fA-F]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});")]
    private static partial Regex Entity();

    [GeneratedRegex("^[0-9]+(?=[.)])")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex("www\\.", RegexOptions.IgnoreCase)]
    private static partial Regex Www();

    private abstract record Inline;

    private sealed record Text(string Value) : Inline;

    private sealed record Strong(List<Inline> Children) : Inline;

    private sealed record Em(List<Inline> Children) : Inline;

    private abstract record Block;

    private sealed record Paragraph(List<List<Inline>> Lines) : Block;

    private sealed record ListBlock(bool Ordered, List<List<List<Inline>>> Items) : Block;

    private sealed record Quote(List<Block> Blocks) : Block;

    /// <summary>The text as CommonMark of the app's subset, one string with <c>\n</c> line ends.</summary>
    public static string Render(string text) => string.Join("\n", Emit(Parse(text, 0)));

    /// <summary>
    /// The text as the lines of a block quote that begins with <paramref name="lead"/> (Markdown already, e.g. a character's bold name): on the
    /// first line of a leading paragraph, else as a paragraph of its own.
    /// </summary>
    public static string RenderQuoted(string lead, string text)
    {
        var blocks = Parse(text, 0);
        var lines = Emit(blocks);
        if (blocks.Count > 0 && blocks[0] is Paragraph)
        {
            lines[0] = lead + " " + lines[0];
        }
        else
        {
            lines.InsertRange(0, lines.Count == 0 ? [lead] : [lead, ""]);
        }
        return string.Join("\n", lines.Select(line => line.Length == 0 ? ">" : "> " + line));
    }

    /// <summary>
    /// A name, title or other one-line text inside the story's own markup: every character that could be markup escaped, its line breaks spaces.
    /// </summary>
    public static string Escape(string text) => EscapeText(text.ReplaceLineEndings(" "), lineStart: true, hash: true);

    // ---- Reading, as markdown.js reads ----

    private static List<Block> Parse(string text, int depth)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        bool IsQuote(string line) => depth < MaxQuoteDepth && QuoteMarker().IsMatch(line);
        bool IsListItem(string line) => BulletMarker().IsMatch(line) || OrderedMarker().IsMatch(line);
        var blocks = new List<Block>();
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (JsTrim(line).Length == 0)
            {
                i++;
            }
            else if (IsQuote(line))
            {
                var quoted = new List<string>();
                while (i < lines.Length && IsQuote(lines[i]))
                {
                    quoted.Add(QuoteMarker().Replace(lines[i++], "", 1));
                }
                blocks.Add(new Quote(Parse(string.Join("\n", quoted), depth + 1)));
            }
            else if (IsListItem(line))
            {
                var marker = BulletMarker().IsMatch(line) ? BulletMarker() : OrderedMarker();
                var items = new List<List<List<Inline>>>();
                while (i < lines.Length && marker.IsMatch(lines[i]))
                {
                    var item = new List<string> { marker.Replace(lines[i++], "", 1) };
                    // Indented lines continue the item.
                    while (i < lines.Length && Continued().IsMatch(lines[i]) && !IsListItem(lines[i]))
                    {
                        item.Add(JsTrim(lines[i++]));
                    }
                    items.Add([.. item.Select(ParseInline)]);
                }
                blocks.Add(new ListBlock(marker == OrderedMarker(), items));
            }
            else
            {
                var paragraph = new List<List<Inline>>();
                while (i < lines.Length && JsTrim(lines[i]).Length > 0 && !IsQuote(lines[i]) && !IsListItem(lines[i]))
                {
                    paragraph.Add(ParseInline(JsTrim(lines[i++])));
                }
                blocks.Add(new Paragraph(paragraph));
            }
        }
        return blocks;
    }

    /// <summary>Inline emphasis as markdown.js finds it: a mark that found no closer from one position is never searched for again.</summary>
    private static List<Inline> ParseInline(string text)
    {
        var nodes = new List<Inline>();
        var unclosedFrom = new Dictionary<string, int>(StringComparer.Ordinal);
        var plain = 0;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch is not ('*' or '_'))
            {
                i++;
                continue;
            }
            var mark = i + 1 < text.Length && text[i + 1] == ch ? new string(ch, 2) : new string(ch, 1);
            var close = -1;
            if (CanOpen(text, i, mark) && i < unclosedFrom.GetValueOrDefault(mark, int.MaxValue))
            {
                close = FindClose(text, i + mark.Length, mark);
                if (close == -1)
                {
                    unclosedFrom[mark] = i;
                }
            }
            if (close == -1)
            {
                i += mark.Length;
                continue;
            }
            if (i > plain)
            {
                nodes.Add(new Text(text[plain..i]));
            }
            var children = ParseInline(text[(i + mark.Length)..close]);
            nodes.Add(mark.Length == 2 ? new Strong(children) : new Em(children));
            i = close + mark.Length;
            plain = i;
        }
        if (plain < text.Length)
        {
            nodes.Add(new Text(text[plain..]));
        }
        return nodes;
    }

    private static bool CanOpen(string text, int at, string mark)
    {
        var after = at + mark.Length;
        if (after >= text.Length || IsSpace(text[after]))
        {
            return false;
        }
        return mark[0] != '_' || at == 0 || !IsWord(text[at - 1]);
    }

    private static int FindClose(string text, int from, string mark)
    {
        var ch = mark[0];
        for (var j = text.IndexOf(mark, from, StringComparison.Ordinal); j != -1; j = text.IndexOf(mark, j + 1, StringComparison.Ordinal))
        {
            if (j == from || IsSpace(text[j - 1]))
            {
                continue;
            }
            if (mark.Length == 1 && (NextIs(text, j + 1, ch) || text[j - 1] == ch))
            {
                continue;
            }
            if (ch == '_' && j + mark.Length < text.Length && IsWord(text[j + mark.Length]))
            {
                continue;
            }
            return j;
        }
        return -1;
    }

    /// <summary>The text without the white space at either end, as JavaScript's <c>trim()</c> takes it (a byte order mark too, unlike .NET's).</summary>
    private static string JsTrim(string text)
    {
        var (from, to) = (0, text.Length);
        while (from < to && IsSpace(text[from]))
        {
            from++;
        }
        while (to > from && IsSpace(text[to - 1]))
        {
            to--;
        }
        return text[from..to];
    }

    private static bool NextIs(string text, int at, char ch) => at < text.Length && text[at] == ch;

    private static bool IsSpace(char c) => char.IsWhiteSpace(c) || c == '\uFEFF';

    /// <summary>A letter or a number, as JavaScript's <c>[\p{L}\p{N}]</c>.</summary>
    private static bool IsWord(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
        or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber
        or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    // ---- Writing, as CommonMark ----

    /// <summary>The blocks as lines, a blank line between blocks; lists of one kind next to each other alternate their markers, so they stay apart.</summary>
    private static List<string> Emit(List<Block> blocks)
    {
        var lines = new List<string>();
        var bullets = 0;
        var numbers = 0;
        foreach (var block in blocks)
        {
            if (lines.Count > 0)
            {
                lines.Add("");
            }
            switch (block)
            {
                case Paragraph paragraph:
                    lines.AddRange(Broken(paragraph.Lines, ""));
                    break;
                case ListBlock { Ordered: true } list:
                    var delimiter = numbers++ % 2 == 0 ? '.' : ')';
                    lines.AddRange(list.Items.SelectMany((item, n) => Item(item, $"{(n + 1).ToString(CultureInfo.InvariantCulture)}{delimiter} ")));
                    break;
                case ListBlock list:
                    var bullet = bullets++ % 2 == 0 ? "- " : "* ";
                    lines.AddRange(list.Items.SelectMany(item => Item(item, bullet)));
                    break;
                case Quote quote:
                    lines.AddRange(Emit(quote.Blocks).Select(line => line.Length == 0 ? ">" : "> " + line));
                    break;
            }
        }
        return lines;
    }

    private static IEnumerable<string> Item(List<List<Inline>> item, string marker)
    {
        var lines = Broken(item, new string(' ', marker.Length));
        lines[0] = marker + lines[0];
        return lines;
    }

    /// <summary>Lines of one paragraph or item, each but the last ending in a hard line break (a backslash), the later ones indented.</summary>
    private static List<string> Broken(List<List<Inline>> lines, string indent) =>
        [.. lines.Select((line, n) => (n == 0 ? "" : indent) + Line(line).TrimEnd() + (n < lines.Count - 1 ? "\\" : ""))];

    private static string Line(List<Inline> nodes)
    {
        var line = new StringBuilder();
        for (var n = 0; n < nodes.Count; n++)
        {
            line.Append(nodes[n] switch
            {
                Text text => EscapeText(text.Value, lineStart: n == 0, hash: false),
                Strong strong => "**" + Line(strong.Children) + "**",
                Em em => "*" + Line(em.Children) + "*",
                _ => "",
            });
        }
        return line.ToString();
    }

    /// <summary>
    /// Text escaped so it stays text: the characters of <see cref="AlwaysEscaped"/>, an entity's <c>&amp;</c>, at a line's start its first ASCII
    /// punctuation and the <c>.</c> or <c>)</c> after a number (an ordered list), doubled <c>+</c> and <c>%</c>, a scheme's colon and <c>www.</c>;
    /// with <paramref name="hash"/> every <c>#</c> too (a heading's closing marks).
    /// </summary>
    /// <summary>Whether the character at <paramref name="i"/> could start markup other than the subset's, and so gets a backslash.</summary>
    private static bool NeedsEscape(string text, int i, bool lineStart, bool hash)
    {
        var c = text[i];
        if (AlwaysEscaped.Contains(c, StringComparison.Ordinal) || (hash && c == '#'))
        {
            return true;
        }
        if (c == '&')
        {
            return Entity().IsMatch(text.AsSpan(i));
        }
        if (EscapedWhenDoubled.Contains(c, StringComparison.Ordinal))
        {
            return (i > 0 && text[i - 1] == c) || (i + 1 < text.Length && text[i + 1] == c);
        }
        if (c == ':')
        {
            return SchemeColon(text, i);
        }
        return lineStart && i == 0 && AsciiPunctuation.Contains(c, StringComparison.Ordinal);
    }

    /// <summary>
    /// A colon right after a letter and right before something other than a space: where an autolink's scheme ends (<c>https://</c>,
    /// <c>mailto:</c>, <c>tel:</c>). "12:30" and "note: done" keep theirs.
    /// </summary>
    private static bool SchemeColon(string text, int i)
    {
        var afterLetter = i > 0 && char.IsAsciiLetter(text[i - 1]);
        var beforeText = i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]);
        return afterLetter && beforeText;
    }

    private static string EscapeText(string text, bool lineStart, bool hash)
    {
        var escaped = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            if (NeedsEscape(text, i, lineStart, hash))
            {
                escaped.Append('\\');
            }
            escaped.Append(text[i]);
        }
        var result = escaped.ToString();
        if (lineStart && LeadingNumber().Match(result) is { Success: true } number)
        {
            result = result.Insert(number.Length, "\\");
        }
        return Www().Replace(result, match => match.Value[..3] + "\\.");
    }
}
