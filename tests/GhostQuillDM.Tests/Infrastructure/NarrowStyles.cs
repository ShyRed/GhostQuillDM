using System.Text.RegularExpressions;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>What <c>app.css</c> has for a narrow screen (#129, spec §8): the tests have no layout of their own, so what only the stylesheet does is read from it.</summary>
public static partial class NarrowStyles
{
    /// <summary>The rules for a narrow screen, in their order. A phone in landscape is up to 956 px wide, and a screen of 3840 px has 960 of them at 400 %.</summary>
    public static List<(string Selector, string Body)> Rules()
    {
        var css = Comment().Replace(File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "css", "app.css")), "");
        return [.. Block().Matches(css).SelectMany(block => Rule().Matches(block.Groups[1].Value)).Select(m => (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()))];
    }

    /// <summary>Fails unless the rule for exactly this selector has this declaration.</summary>
    public static void AssertHas(string selector, string declaration) =>
        Assert.Contains(Rules(), rule => rule.Selector == selector && rule.Body.Contains(declaration, StringComparison.Ordinal));

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"@media \(max-width: 960px\) \{((?:[^{}]*\{[^{}]*\})*)\s*\}")]
    private static partial Regex Block();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}")]
    private static partial Regex Rule();
}
