using System.Text;
using GhostQuillDM.Adventures;

namespace GhostQuillDM.Export;

/// <summary>One exported file: its bytes, content type and download name.</summary>
public sealed record ExportFile(byte[] Content, string ContentType, string Name);

/// <summary>
/// Exporting an adventure (#26, spec §11, ADR-0031) as its Markdown story or its JSON data, in any state. The host exports on the adventure's own
/// route: players get <c>not_host</c>, everyone else NotFound, admins who take no part included (spec §3), as for the Codex. Admins export any
/// adventure on theirs, as they read its call log and memory. A read, not a command: it waits for no queue, and its one read transaction gives a
/// consistent snapshot.
/// </summary>
public sealed class ExportService(ExportStore store, AdventureStore adventures, TimeProvider clock)
{
    public const string Markdown = "markdown";
    public const string Json = "json";

    /// <summary>The host's export of the adventure in <paramref name="format"/> (<see cref="Markdown"/> or <see cref="Json"/>).</summary>
    public async Task<Outcome<ExportFile>> HostAsync(long userId, long id, string format, CancellationToken ct = default) =>
        await adventures.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => await FileAsync(id, format, ct) is { } file ? Outcome<ExportFile>.Ok(file) : Outcome<ExportFile>.NotFound(),
            AdventureRole.Player => Outcome<ExportFile>.NotHost(),
            _ => Outcome<ExportFile>.NotFound(),
        };

    /// <summary>An admin's export of any adventure; null when it does not exist.</summary>
    public Task<ExportFile?> AdminAsync(long id, string format, CancellationToken ct = default) => FileAsync(id, format, ct);

    private async Task<ExportFile?> FileAsync(long id, string format, CancellationToken ct)
    {
        if (await store.ReadAsync(id, clock.GetUtcNow(), ct) is not { } export)
        {
            return null;
        }
        return format == Markdown
            ? new ExportFile(Encoding.UTF8.GetBytes(MarkdownStory.Render(export)), "text/markdown; charset=utf-8", FileName(export.Adventure.Title, "md"))
            : new ExportFile(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(export, ExportJsonContext.File.AdventureExport),
                "application/json; charset=utf-8", FileName(export.Adventure.Title, "json"));
    }

    /// <summary>
    /// The download's name: the title in lower-case ASCII letters and digits, German umlauts and ß spelled out, everything else a single hyphen, at
    /// most 60 characters ("Die versunkene Krone!" is "die-versunkene-krone.md"); "adventure" when nothing is left.
    /// </summary>
    internal static string FileName(string title, string extension)
    {
        var slug = new StringBuilder();
        foreach (var spelled in title.ToLowerInvariant().Select(Spelled))
        {
            if (spelled == "-" && (slug.Length == 0 || slug[^1] == '-'))
            {
                continue;
            }
            slug.Append(spelled);
        }
        var name = slug.ToString(0, Math.Min(slug.Length, 60)).Trim('-');
        return $"{(name.Length == 0 ? "adventure" : name)}.{extension}";
    }

    /// <summary>One character of the title in the file name: an ASCII letter or digit as it is, an umlaut or ß spelled out, anything else a hyphen.</summary>
    private static string Spelled(char c) => c switch
    {
        'ä' => "ae",
        'ö' => "oe",
        'ü' => "ue",
        'ß' => "ss",
        _ when char.IsAsciiLetterOrDigit(c) => c.ToString(),
        _ => "-",
    };
}
