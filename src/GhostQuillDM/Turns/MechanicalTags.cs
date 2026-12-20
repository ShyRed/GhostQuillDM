using System.Globalization;
using System.Text;

namespace GhostQuillDM.Turns;

/// <summary>The kinds of mechanical tag (ADR-0019): the keyword of a tag line, the same in every adventure language.</summary>
public static class MechanicalTagKinds
{
    /// <summary><c>[[check: Name | Attribute | Difficulty]]</c>: the character's player is asked to roll.</summary>
    public const string Check = "check";

    /// <summary><c>[[hp: Name | -3]]</c>: damage, or healing with a plus sign.</summary>
    public const string Hp = "hp";

    /// <summary><c>[[condition+: Name | poisoned]]</c>.</summary>
    public const string ConditionAdded = "condition+";

    /// <summary><c>[[condition-: Name | poisoned]]</c>.</summary>
    public const string ConditionRemoved = "condition-";

    /// <summary><c>[[item+: Name | rope]]</c>.</summary>
    public const string ItemGained = "item+";

    /// <summary><c>[[item-: Name | rope]]</c>.</summary>
    public const string ItemLost = "item-";

    public static readonly IReadOnlyList<string> All = [Check, Hp, ConditionAdded, ConditionRemoved, ItemGained, ItemLost];
}

/// <summary>
/// One mechanical tag of a DM turn: its <see cref="Kind"/> (<see cref="MechanicalTagKinds"/>), the character it names as the DM wrote
/// it, and its arguments: the attribute and difficulty of a check, the HP change, or the condition's or item's text.
/// </summary>
public sealed record MechanicalTag(string Kind, string Character, string? Attribute = null, int? Difficulty = null, int? Amount = null,
    string? Text = null);

/// <summary>
/// A DM turn split into what players see and what the server applies: the <see cref="Narration"/> without any tag, the tags that parse,
/// and whether anything tag-like did not parse or the turn ended in the middle of a tag (<see cref="Malformed"/>: then the utility model
/// is asked to extract the tags, ADR-0019).
/// </summary>
public sealed record ParsedTurn(string Narration, IReadOnlyList<MechanicalTag> Tags, bool Malformed);

/// <summary>
/// The mechanical tag line format (ADR-0019), e.g. <c>[[hp: Mira | -3]]</c>: a keyword (<see cref="MechanicalTagKinds"/>), a colon, and
/// the arguments separated by <c>|</c>, the character's name first. A tag starts with <c>[[</c>, or with one <c>[</c> directly followed by
/// a keyword and a colon (small models drop a bracket), and ends at its closing brackets or the end of its line. Every tag is hidden
/// from players, whether it parses or not; <see cref="TagFilter"/> finds them in the same way while a turn streams.
/// </summary>
public static class MechanicalTags
{
    /// <summary>The longest name, attribute, condition or item a tag may carry, in code points.</summary>
    public const int TextMax = 60;

    /// <summary>The range of a check's difficulty.</summary>
    public const int DifficultyMin = 1, DifficultyMax = 40;

    /// <summary>The largest HP change one tag may make.</summary>
    public const int AmountMax = 999;

    /// <summary>Splits a DM turn into its narration (tags removed, lines left empty by them dropped) and its tags.</summary>
    public static ParsedTurn Parse(string text)
    {
        var scanner = new TagFilter();
        var visible = new StringBuilder(scanner.Push(text));
        visible.Append(scanner.Finish());
        var tags = new List<MechanicalTag>();
        var malformed = false;
        foreach (var span in scanner.Spans)
        {
            if (span.Closed && TryParse(span.Text) is { } tag)
            {
                tags.Add(tag);
            }
            else
            {
                malformed = true;
            }
        }
        return new ParsedTurn(Tidy(visible.ToString(), scanner.Spans.Count > 0), tags, malformed);
    }

    /// <summary>The tags as tag lines, one per line, in the fixed format (e.g. for the host's editor).</summary>
    public static string Format(IEnumerable<MechanicalTag> tags) => string.Join("\n", tags.Select(Format));

    public static string Format(MechanicalTag tag) => tag.Kind switch
    {
        MechanicalTagKinds.Check => FormattableString.Invariant($"[[check: {tag.Character} | {tag.Attribute} | {tag.Difficulty}]]"),
        MechanicalTagKinds.Hp => FormattableString.Invariant($"[[hp: {tag.Character} | {tag.Amount:+0;-0;+0}]]"),
        _ => $"[[{tag.Kind}: {tag.Character} | {tag.Text}]]",
    };

    /// <summary>The keyword a tag's head spells (whitespace removed, lower case), if it is one.</summary>
    internal static string? Keyword(string head)
    {
        var keyword = Normalized(head);
        return MechanicalTagKinds.All.Contains(keyword) ? keyword : null;
    }

    /// <summary>Whether <paramref name="head"/> (whitespace removed, lower case) could still grow into a keyword.</summary>
    internal static bool CouldBeKeyword(string head)
    {
        var start = Normalized(head);
        return MechanicalTagKinds.All.Any(k => k.StartsWith(start, StringComparison.Ordinal));
    }

    private static string Normalized(string head) =>
        string.Concat(head.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

    /// <summary>A closed tag span (brackets included) as a tag, or null if it does not parse.</summary>
    private static MechanicalTag? TryParse(string span)
    {
        var inner = span.Trim().TrimStart('[').TrimEnd(']');
        var colon = inner.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || Keyword(inner[..colon]) is not { } kind)
        {
            return null;
        }
        var args = inner[(colon + 1)..].Split('|').Select(a => a.Trim()).ToArray();
        if (args.Any(a => a.Length == 0 || a.EnumerateRunes().Count() > TextMax))
        {
            return null;
        }
        return (kind, args.Length) switch
        {
            (MechanicalTagKinds.Check, 3) when int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var difficulty)
                && difficulty is >= DifficultyMin and <= DifficultyMax => new MechanicalTag(kind, args[0], Attribute: args[1], Difficulty: difficulty),
            (MechanicalTagKinds.Hp, 2) when Signed(args[1]) is { } amount => new MechanicalTag(kind, args[0], Amount: amount),
            (MechanicalTagKinds.ConditionAdded or MechanicalTagKinds.ConditionRemoved or MechanicalTagKinds.ItemGained or MechanicalTagKinds.ItemLost, 2) =>
                new MechanicalTag(kind, args[0], Text: args[1]),
            _ => null,
        };
    }

    /// <summary>A signed HP change (<c>+2</c>, <c>-3</c>, <c>−3</c> with a real minus sign); an unsigned number is ambiguous and refused.</summary>
    private static int? Signed(string text)
    {
        if (text.Length < 2 || text[0] is not ('+' or '-' or '−'))
        {
            return null;
        }
        return int.TryParse(text.AsSpan(1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= AmountMax
            ? (text[0] == '+' ? value : -value)
            : null;
    }

    /// <summary>The narration once its tags are gone: lines they left empty dropped, trailing white space trimmed.</summary>
    private static string Tidy(string visible, bool hadTags)
    {
        if (!hadTags)
        {
            return visible;
        }
        var lines = visible.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd()).ToList();
        var kept = new List<string>();
        foreach (var line in lines)
        {
            // At most one empty line in a row: a removed tag line between two paragraphs must not leave a gap.
            if (line.Length == 0 && kept.Count > 0 && kept[^1].Length == 0)
            {
                continue;
            }
            kept.Add(line);
        }
        return string.Join("\n", kept).Trim('\n');
    }
}

/// <summary>A tag found in a text: its raw characters (never shown) and whether it ended with its closing brackets.</summary>
public sealed record TagSpan(string Text, bool Closed);

/// <summary>
/// Hides mechanical tags from text as it streams in pieces (ADR-0019): what <see cref="Push"/> returns never contains any part of a tag,
/// even when a tag is split across pieces, because a possible tag start (<c>[</c>, <c>[c</c>, …) is held back until it is known to be one
/// or not. <see cref="Finish"/> returns what is still held back once the text has ended. The tags found are in <see cref="Spans"/>.
/// The same filter splits a finished turn (<see cref="MechanicalTags.Parse"/>), so what streams and what is stored hide the same text.
/// </summary>
public sealed class TagFilter
{
    /// <summary>How long a held-back start may grow before it can no longer become a tag (a keyword with spaces and a colon).</summary>
    private const int CandidateMax = 24;

    private enum State { Text, Candidate, Tag }

    private readonly StringBuilder _held = new();
    private readonly List<TagSpan> _spans = [];
    private State _state = State.Text;
    private bool _double;

    /// <summary>The tags found so far, in order, parsed or not.</summary>
    public IReadOnlyList<TagSpan> Spans => _spans;

    /// <summary>Takes the next piece of text and returns the part of it (and of what was held back) that is no tag.</summary>
    public string Push(string piece)
    {
        var visible = new StringBuilder();
        foreach (var c in piece)
        {
            Step(c, visible);
        }
        return visible.ToString();
    }

    /// <summary>
    /// The text has ended: a held-back <c>[</c> alone is ordinary text and returned; a longer possible start or an open tag is a tag cut
    /// off in the middle, hidden and recorded as not closed.
    /// </summary>
    public string Finish()
    {
        var rest = "";
        switch (_state)
        {
            case State.Candidate when _held.Length == 1:
                rest = _held.ToString();
                break;
            case State.Candidate or State.Tag:
                _spans.Add(new TagSpan(_held.ToString(), Closed: false));
                break;
        }
        _held.Clear();
        _state = State.Text;
        return rest;
    }

    private void Step(char c, StringBuilder visible)
    {
        switch (_state)
        {
            case State.Text:
                if (c == '[')
                {
                    _held.Append(c);
                    _state = State.Candidate;
                }
                else
                {
                    visible.Append(c);
                }
                break;
            case State.Candidate:
                Candidate(c, visible);
                break;
            case State.Tag:
                if (c is '\n' or '\r')
                {
                    // A tag never spans lines: one still open at the line's end was cut off. The line break itself is text.
                    _spans.Add(new TagSpan(_held.ToString(), Closed: false));
                    _held.Clear();
                    _state = State.Text;
                    visible.Append(c);
                    break;
                }
                _held.Append(c);
                if (c == ']' && (!_double || _held.Length >= 4 && _held[^2] == ']'))
                {
                    _spans.Add(new TagSpan(_held.ToString(), Closed: true));
                    _held.Clear();
                    _state = State.Text;
                }
                break;
        }
    }

    private void Candidate(char c, StringBuilder visible)
    {
        if (c == '[' && _held.Length == 1)
        {
            _held.Append(c);
            _double = true;
            _state = State.Tag;
            return;
        }
        if (c is not ('\n' or '\r' or '[') && _held.Length < CandidateMax)
        {
            var head = _held.ToString(1, _held.Length - 1);
            if (c == ':' && MechanicalTags.Keyword(head) is not null)
            {
                _held.Append(c);
                _double = false;
                _state = State.Tag;
                return;
            }
            if (MechanicalTags.CouldBeKeyword(head + c))
            {
                _held.Append(c);
                return;
            }
        }
        // Not a tag after all: what was held back is text, and this character starts over (it may open a tag itself).
        visible.Append(_held);
        _held.Clear();
        _state = State.Text;
        Step(c, visible);
    }
}
