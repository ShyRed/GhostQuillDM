using System.Text;
using System.Text.Json;
using GhostQuillDM.Adventures;

namespace GhostQuillDM.Export;

/// <summary>The two files an adventure exports as (#26).</summary>
public enum ExportFormat { Markdown, Json }

/// <summary>
/// One exported file: its bytes, content type and download names: <see cref="Name"/> in ASCII, and <see cref="NameStar"/> in the title's own letters
/// when they differ (sent as RFC 6266's <c>filename*</c>, which browsers prefer).
/// </summary>
public sealed record ExportFile(byte[] Content, string ContentType, string Name, string? NameStar);

/// <summary>
/// Exporting an adventure (#26, spec §11, ADR-0031) as its Markdown story or its JSON data, in any state. The host exports on the adventure's own
/// route: players get <c>not_host</c>, everyone else NotFound, admins who take no part included (spec §3), as for the Codex. Admins export any
/// adventure on theirs (<see cref="ExportAsync"/>), as they read its call log and memory. A read, not a command: it waits for no queue, and its one
/// read transaction gives a consistent snapshot.
/// </summary>
public sealed class ExportService(ExportStore store, AdventureStore adventures, TimeProvider clock)
{
    /// <summary>At most this many characters of the title name the file.</summary>
    private const int NameMax = 60;

    /// <summary>The host's export of the adventure.</summary>
    public async Task<Outcome<ExportFile>> HostAsync(long userId, long id, ExportFormat format, CancellationToken ct = default) =>
        await adventures.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => await ExportAsync(id, format, ct) is { } file ? Outcome<ExportFile>.Ok(file) : Outcome<ExportFile>.NotFound(),
            AdventureRole.Player => Outcome<ExportFile>.NotHost(),
            _ => Outcome<ExportFile>.NotFound(),
        };

    /// <summary>The adventure's export, whoever asks (admins, or the host once checked); null when it does not exist.</summary>
    public async Task<ExportFile?> ExportAsync(long id, ExportFormat format, CancellationToken ct = default)
    {
        if (await store.ReadAsync(id, clock.GetUtcNow(), ct) is not { } export)
        {
            return null;
        }
        return format switch
        {
            ExportFormat.Markdown => File(Encoding.UTF8.GetBytes(MarkdownStory.Render(export)), "text/markdown; charset=utf-8", export.Adventure, "md"),
            ExportFormat.Json => File(JsonSerializer.SerializeToUtf8Bytes(export, ExportJson.Export), "application/json; charset=utf-8", export.Adventure,
                "json"),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not an export format."),
        };
    }

    private static ExportFile File(byte[] content, string contentType, ExportAdventure adventure, string extension)
    {
        var (name, nameStar) = FileNames(adventure.Title, adventure.Id, extension);
        return new ExportFile(content, contentType, name, nameStar);
    }

    /// <summary>
    /// The download's names. In ASCII: the title in lower case, German umlauts and ß spelled out, other accented Latin, Greek and Cyrillic letters
    /// by their base letter where it is ASCII, everything else a single hyphen, at most 60 characters ("Été à Paris" is <c>ete-a-paris.md</c>), or
    /// <c>adventure-{id}</c> when nothing is left. In the title's own letters (any script, lower case, the rest hyphens), when that differs and
    /// keeps a letter ("Тёмный лес" is <c>тёмный-лес.md</c>); null otherwise.
    /// </summary>
    internal static (string Name, string? NameStar) FileNames(string title, long id, string extension)
    {
        var lower = title.ToLowerInvariant();
        var ascii = Slug(lower.Select(Ascii));
        var unicode = Slug(lower.Select(c => char.IsLetterOrDigit(c) ? c.ToString() : "-"));
        var name = $"{(ascii.Length == 0 ? $"adventure-{id}" : ascii)}.{extension}";
        var nameStar = $"{unicode}.{extension}";
        return (name, unicode.Length == 0 || nameStar == name ? null : nameStar);
    }

    /// <summary>The pieces joined, runs of hyphens as one, none at either end, cut at <see cref="NameMax"/>.</summary>
    private static string Slug(IEnumerable<string> pieces)
    {
        var slug = new StringBuilder();
        foreach (var piece in pieces.Where(p => p != "-" || (slug.Length > 0 && slug[^1] != '-')))
        {
            slug.Append(piece);
        }
        return slug.ToString(0, Math.Min(slug.Length, NameMax)).Trim('-');
    }

    /// <summary>One lower-case character of the title in the ASCII name.</summary>
    private static string Ascii(char c) => c switch
    {
        'ä' => "ae",
        'ö' => "oe",
        'ü' => "ue",
        'ß' => "ss",
        _ when char.IsAsciiLetterOrDigit(c) => c.ToString(),
        _ when BaseLetters.Value.TryGetValue(c, out var letter) => letter.ToString(),
        _ => "-",
    };

    /// <summary>
    /// The ASCII base letter of each precomposed letter of <see cref="StoryNameCompositions"/> (a letter and one mark), followed through letters
    /// composed of composed letters ("ǖ" is ü with a macron, so u).
    /// </summary>
    private static readonly Lazy<Dictionary<char, char>> BaseLetters = new(() =>
    {
        var bases = new Dictionary<char, char>();
        var table = StoryNameCompositions.Table;
        for (var i = 0; i + 2 < table.Length; i += 3)
        {
            bases[table[i + 2]] = table[i];
        }
        var ascii = new Dictionary<char, char>();
        foreach (var composed in bases.Keys)
        {
            var letter = composed;
            for (var steps = 0; steps < 4 && bases.TryGetValue(letter, out var next); steps++)
            {
                letter = next;
            }
            if (char.IsAsciiLetter(letter))
            {
                ascii[composed] = char.ToLowerInvariant(letter);
            }
        }
        return ascii;
    });
}
