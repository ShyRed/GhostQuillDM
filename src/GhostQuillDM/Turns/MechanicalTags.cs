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
/// <see cref="CharacterId"/> is the character with a player that name was when the attempt was stored (null: nobody playing), so a rename
/// afterwards changes nothing about whom the tag applies to.
/// </summary>
public sealed record MechanicalTag(string Kind, string Character, string? Attribute = null, int? Difficulty = null, int? Amount = null,
    string? Text = null, long? CharacterId = null);

/// <summary>
/// A DM turn split into what players see and what the server applies: the <see cref="Narration"/> without any tag, the tags that parse,
/// and the tags that did not, a tag cut off in the middle included (<see cref="Broken"/>, as written: the utility model is asked to rewrite
/// them, ADR-0019).
/// </summary>
public sealed record ParsedTurn(string Narration, IReadOnlyList<MechanicalTag> Tags, IReadOnlyList<string> Broken)
{
    /// <summary>Whether a tag did not parse or the turn ended in the middle of one.</summary>
    public bool Malformed => Broken.Count > 0;
}

/// <summary>
/// The mechanical tag line format (ADR-0019), e.g. <c>[[hp: Mira | -3]]</c>: a keyword (<see cref="MechanicalTagKinds"/>), a colon, and
/// the arguments separated by <c>|</c>, the character's name first. A tag starts with <c>[[</c>, a known keyword and a colon, and ends at
/// the last bracket of its closing <c>]]</c> or at the end of its line. Every tag is hidden from players, whether its arguments parse or not;
/// any other bracketed text (<c>[[Closed]]</c>, <c>[Check: …]</c>) is narration. <see cref="TagFilter"/> finds tags in the same way while a
/// turn streams.
/// </summary>
public static class MechanicalTags
{
    /// <summary>The longest name, attribute, condition or item a tag may carry, in code points.</summary>
    public const int TextMax = 60;

    /// <summary>The range of a check's difficulty.</summary>
    public const int DifficultyMin = 1, DifficultyMax = 40;

    /// <summary>The largest HP change one tag may make.</summary>
    public const int AmountMax = 999;

    /// <summary>
    /// Splits a DM turn into its narration and its tags. The narration is the turn without its tags; a line that held only tags is dropped
    /// (with an empty line it would leave doubled), and nothing else changes.
    /// </summary>
    public static ParsedTurn Parse(string text)
    {
        var scanner = new TagFilter();
        var visible = scanner.Push(text) + scanner.Finish();
        var tags = new List<MechanicalTag>();
        var broken = new List<string>();
        foreach (var span in scanner.Spans)
        {
            if (span.Closed && TryParse(span.Text) is { } tag)
            {
                tags.Add(tag);
            }
            else
            {
                broken.Add(span.Text);
            }
        }
        return new ParsedTurn(Tidy(visible, scanner.Spans.Select(span => span.Line).ToHashSet()), tags, broken);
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

    /// <summary>A closed tag span (its <c>[[</c> and <c>]]</c> included) as a tag, or null if it does not parse.</summary>
    private static MechanicalTag? TryParse(string span)
    {
        var inner = span[2..^2];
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

    /// <summary>
    /// A signed HP change (<c>+2</c>, <c>-3</c>, or <c>−3</c> and <c>–3</c> with a real minus sign or an en dash); an unsigned number is
    /// ambiguous and refused.
    /// </summary>
    private static int? Signed(string text)
    {
        if (text.Length < 2 || text[0] is not ('+' or '-' or '−' or '–'))
        {
            return null;
        }
        return int.TryParse(text.AsSpan(1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= AmountMax
            ? (text[0] == '+' ? value : -value)
            : null;
    }

    /// <summary>
    /// The narration once its tags are gone: the lines that held tags (<paramref name="tagLines"/>, numbered from 0) and are now blank are
    /// dropped, and an empty line they leave next to another one; trailing blank lines go. Everything else stays as it was, trailing spaces
    /// (Markdown hard breaks) included.
    /// </summary>
    private static string Tidy(string visible, IReadOnlySet<int> tagLines)
    {
        if (tagLines.Count == 0)
        {
            return visible;
        }
        var lines = visible.Split('\n');
        var kept = new List<string>();
        var dropped = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (tagLines.Contains(i) && string.IsNullOrWhiteSpace(lines[i]))
            {
                dropped = true;
                continue;
            }
            if (dropped && IsBlank(lines[i]) && kept.Count > 0 && IsBlank(kept[^1]))
            {
                continue;
            }
            dropped = false;
            kept.Add(lines[i]);
        }
        while (kept.Count > 0 && IsBlank(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }
        return string.Join("\n", kept);
    }

    private static bool IsBlank(string line) => line.Trim('\r').Length == 0;
}

/// <summary>A tag found in a text: its raw characters (never shown), whether it ended with its closing brackets, and its line (from 0).</summary>
public sealed record TagSpan(string Text, bool Closed, int Line);

/// <summary>
/// Hides mechanical tags from text as it streams in pieces (ADR-0019): what <see cref="Push"/> returns never contains any part of a tag,
/// even when a tag is split across pieces, because a possible tag start (<c>[</c>, <c>[[</c>, <c>[[hp</c>, …) is held back until it is known
/// to be one (<c>[[</c>, a keyword, a colon) or not. A line that holds nothing but a single-bracket tag (<c>[hp: Mira | -3]</c>, a bracket a
/// small model dropped) is hidden too and recorded as broken: such a start is held back only at the start of a line, until the line shows
/// whether anything else follows (then it was narration). <see cref="Finish"/> returns what is still held back once the text has ended. The
/// tags found are in <see cref="Spans"/>. The same filter splits a finished turn (<see cref="MechanicalTags.Parse"/>), so what streams and
/// what is stored hide the same text. Line breaks are never hidden.
/// </summary>
public sealed class TagFilter
{
    /// <summary>How long a held-back start may grow before it can no longer become a tag (brackets, a keyword with spaces and a colon).</summary>
    private const int CandidateMax = 24;

    private enum State { Text, Candidate, Tag, Closing, SingleTag, SingleEnd }

    private readonly StringBuilder _held = new();
    private readonly StringBuilder _trailing = new();
    private readonly List<TagSpan> _spans = [];
    private State _state = State.Text;
    private int _line;
    private bool _atLineStart = true;
    private bool _candidateAtLineStart;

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
    /// The text has ended. A held-back start that is only brackets is ordinary text and returned; one that has begun a keyword, or an open
    /// tag, is a tag cut off in the middle: hidden, and recorded as not closed. A tag that has just closed is recorded; a single-bracket tag
    /// alone on its line is recorded as broken.
    /// </summary>
    public string Finish()
    {
        var rest = "";
        switch (_state)
        {
            case State.Candidate when _held.ToString().All(c => c == '['):
                rest = _held.ToString();
                break;
            case State.Candidate or State.Tag or State.SingleTag or State.SingleEnd:
                _spans.Add(new TagSpan(_held.ToString(), Closed: false, _line));
                break;
            case State.Closing:
                _spans.Add(new TagSpan(_held.ToString(), Closed: true, _line));
                break;
        }
        _held.Clear();
        _trailing.Clear();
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
                    _candidateAtLineStart = _atLineStart;
                    _state = State.Candidate;
                }
                else
                {
                    Show(c, visible);
                }
                break;
            case State.Candidate:
                Candidate(c, visible);
                break;
            case State.Tag or State.SingleTag:
                if (c is '\n' or '\r')
                {
                    // A tag never spans lines: one still open at the line's end was cut off. The line break itself is text.
                    EndBroken(c, visible);
                    break;
                }
                _held.Append(c);
                if (_state == State.SingleTag && c == ']')
                {
                    _state = State.SingleEnd;
                }
                else if (c == ']' && _held[^2] == ']')
                {
                    _state = State.Closing;
                }
                break;
            case State.Closing:
                if (c == ']')
                {
                    // Still the closing brackets: a tag ends at the last one, so a bracket in its text (an item "map [old]") stays in it.
                    _held.Append(c);
                    break;
                }
                _spans.Add(new TagSpan(_held.ToString(), Closed: true, _line));
                _held.Clear();
                _state = State.Text;
                Step(c, visible);
                break;
            case State.SingleEnd:
                if (c is '\n' or '\r')
                {
                    // Nothing but the single-bracket tag on its line: a tag a bracket short, hidden and broken.
                    EndBroken(c, visible);
                }
                else if (c is ' ' or '\t')
                {
                    _trailing.Append(c);
                }
                else
                {
                    // More text on the line: it was narration in brackets after all.
                    var released = _held.Append(_trailing).ToString();
                    _held.Clear();
                    _trailing.Clear();
                    _state = State.Text;
                    foreach (var held in released)
                    {
                        Show(held, visible);
                    }
                    Step(c, visible);
                }
                break;
        }
    }

    /// <summary>Records the tag held back as not closed (cut off, or a single-bracket tag), and shows the line break that ended it.</summary>
    private void EndBroken(char lineBreak, StringBuilder visible)
    {
        _spans.Add(new TagSpan(_held.ToString(), Closed: false, _line));
        _held.Clear();
        _trailing.Clear();
        _state = State.Text;
        Show(lineBreak, visible);
    }

    private void Show(char c, StringBuilder visible)
    {
        visible.Append(c);
        if (c == '\n')
        {
            _line++;
            _atLineStart = true;
        }
        else if (c is not (' ' or '\t' or '\r'))
        {
            _atLineStart = false;
        }
    }

    private void Candidate(char c, StringBuilder visible)
    {
        var doubled = _held.Length >= 2 && _held[1] == '[';
        if (_held.Length == 1 && c == '[')
        {
            _held.Append(c);
            return;
        }
        if ((doubled || _candidateAtLineStart) && c is not ('\n' or '\r' or '[') && _held.Length < CandidateMax)
        {
            var head = _held.ToString(doubled ? 2 : 1, _held.Length - (doubled ? 2 : 1));
            if (c == ':' && MechanicalTags.Keyword(head) is not null)
            {
                _held.Append(c);
                _state = doubled ? State.Tag : State.SingleTag;
                return;
            }
            if (MechanicalTags.CouldBeKeyword(head + c))
            {
                _held.Append(c);
                return;
            }
        }
        // Not a tag after all: what was held back is text, and this character starts over (it may open a tag itself).
        foreach (var held in _held.ToString())
        {
            Show(held, visible);
        }
        _held.Clear();
        _state = State.Text;
        Step(c, visible);
    }
}
