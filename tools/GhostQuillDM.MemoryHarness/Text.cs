using System.Globalization;

namespace GhostQuillDM.MemoryHarness;

/// <summary>Text the harness writes for people (the console, the report, its messages): always in the invariant culture.</summary>
internal static class Text
{
    /// <summary>The text formatted in the invariant culture.</summary>
    public static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
