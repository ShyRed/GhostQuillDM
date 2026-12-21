using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace GhostQuillDM;

/// <summary>
/// How the names of the story are written and compared (#18, ADR-0009, ADR-0023): character names, entity card names and aliases, and the
/// text the alias trigger searches. One rule for all of them, so a character and a card can never differ only in how a name is spelled.
/// <list type="bullet">
/// <item>Normalized: composed (a decomposed "Jo\u0308rg" is "Jörg"), without format characters (category Cf: soft hyphen, zero-width space,
/// word joiner, bidirectional marks; but the zero-width non-joiner and joiner stay, they spell Persian and Indic names), trimmed, with every run of whitespace as one space. Composition is the canonical composition of NFC for
/// Latin, Greek and Cyrillic letters with combining marks (<see cref="StoryNameCompositions"/>): <see cref="string.Normalize()"/> leaves text
/// as it is in the invariant globalization mode the server runs in. Other scripts stay as written.</item>
/// <item>Compared ordinal ignore-case: umlauts and other letters with a simple case mapping fold ("JÖRG" is "jörg"), but "ß" is not "SS" and
/// the capital "ẞ" is not "ß" ("STRAẞE" is not "straße"): neither has a simple case mapping. Aliases list both spellings when it matters.</item>
/// </list>
/// </summary>
public static class StoryNames
{
    /// <summary>Precomposed letters by base letter and combining mark (<c>base &lt;&lt; 16 | mark</c>).</summary>
    private static readonly FrozenDictionary<int, char> Compositions = Enumerable.Range(0, StoryNameCompositions.Table.Length / 3)
        .ToFrozenDictionary(i => (StoryNameCompositions.Table[3 * i] << 16) | StoryNameCompositions.Table[(3 * i) + 1], i => StoryNameCompositions.Table[(3 * i) + 2]);

    /// <summary>A name or text as it is stored and compared: composed, no format characters, trimmed, whitespace runs as one space.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            var category = char.GetUnicodeCategory(c);
            // Zero-width non-joiner and joiner are part of the spelling in Persian and Indic names (and emoji): kept; other format characters go.
            if (category == UnicodeCategory.Format && c is not ('\u200C' or '\u200D'))
            {
                continue;
            }
            if (category == UnicodeCategory.NonSpacingMark && !space && builder.Length > 0
                && Compositions.TryGetValue((builder[^1] << 16) | c, out var composed))
            {
                builder[^1] = composed;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space)
            {
                builder.Append(' ');
                space = false;
            }
            builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>Whether two names are the same name: equal ordinal ignore-case once normalized (<see cref="Normalize"/>).</summary>
    public static bool Same(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>A comparer that agrees with <see cref="Same"/> for normalized names (keys made with <see cref="Normalize"/>).</summary>
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;
}
