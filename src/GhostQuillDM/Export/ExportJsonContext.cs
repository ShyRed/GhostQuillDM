using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace GhostQuillDM.Export;

/// <summary>
/// Source-generated JSON metadata of the export's contract (#26, ADR-0031), apart from the API's: camelCase like the API, but indented with <c>\n</c> line ends on every platform, every null
/// written (so every export has the same fields), and letters of any script written as they are rather than as <c>\u</c> escapes, so the file reads
/// well. The HTML-sensitive characters stay escaped, as the default encoder does.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AdventureExport))]
internal sealed partial class ExportJsonContext : JsonSerializerContext
{
    /// <summary>The options the export is written and read with.</summary>
    public static ExportJsonContext File { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // The same file on every platform: Environment.NewLine would make it CRLF on Windows.
        NewLine = "\n",
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    });
}
