using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Unicode;

namespace GhostQuillDM.Export;

/// <summary>
/// The JSON of the export's contract (#26, ADR-0031), apart from the API's: camelCase like the API, but indented with <c>\n</c> line ends on every
/// platform, every null written (so every export has the same fields), and letters of any script written as they are rather than as <c>\u</c>
/// escapes, so the file reads well; the HTML-sensitive characters stay escaped. <see cref="Export"/> is the one way to write and read it: the
/// source-generated context is private, so its default options (CRLF on Windows, escaped letters) cannot be used by mistake.
/// </summary>
public static partial class ExportJson
{
    /// <summary>How an export is written and read.</summary>
    public static JsonTypeInfo<AdventureExport> Export => Context.Configured.AdventureExport;

    [JsonSerializable(typeof(AdventureExport))]
    private sealed partial class Context : JsonSerializerContext
    {
        public static Context Configured { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            // The same file on every platform: Environment.NewLine would make it CRLF on Windows.
            NewLine = "\n",
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        });
    }
}
