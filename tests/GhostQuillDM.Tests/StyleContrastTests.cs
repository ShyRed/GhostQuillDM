using System.Globalization;
using System.Text.RegularExpressions;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// The contrasts of the web UI (#123, spec §8), computed from the colours in <c>app.css</c> as WCAG 2.2 defines them: the border of what can be filled in
/// against everything that can be behind it (3 to 1), and coloured text (4.5 to 1), in light and in dark.
/// </summary>
public sealed partial class StyleContrastTests
{
    // What a field or a coloured text can stand on: the page, a card, a badge or a box in a card, a chosen option or an action.
    private static readonly string[] Backgrounds = ["--bg", "--surface", "--surface-2", "--accent-soft"];

    private static readonly string Css = Comment().Replace(File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "css", "app.css")), "");

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"(--[\w-]+):\s*(#[0-9a-f]{6});")]
    private static partial Regex Colour();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}")]
    private static partial Regex Rule();

    /// <summary>The colours of the block that begins with <paramref name="selector"/>.</summary>
    private static Dictionary<string, string> Colours(string selector)
    {
        var start = Css.IndexOf(selector, StringComparison.Ordinal);
        Assert.True(start >= 0, selector);
        return Colour().Matches(Css[start..Css.IndexOf('}', start)]).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
    }

    private static Dictionary<string, string> Theme(string name) => name switch
    {
        "light" => Colours(":root {"),
        "dark by the system" => Colours(":root:not([data-theme=\"light\"]) {"),
        _ => Colours(":root[data-theme=\"dark\"] {"),
    };

    private static double Luminance(string colour)
    {
        double Channel(int at)
        {
            var value = int.Parse(colour.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static void AssertContrast(Dictionary<string, string> colours, string of, string against, double least)
    {
        var contrast = Contrast(colours[of], colours[against]);
        Assert.True(contrast >= least, $"{of} against {against}: {contrast.ToString("0.00", CultureInfo.InvariantCulture)} to 1");
    }

    [Fact]
    public void The_contrast_is_computed_as_wcag_defines_it()
    {
        Assert.Equal(21, Contrast("#000000", "#ffffff"), 2);
        Assert.Equal(4.54, Contrast("#767676", "#ffffff"), 2);
    }

    [Fact]
    public void Dark_is_the_same_whether_the_system_or_the_user_chose_it() =>
        Assert.Equal(Theme("dark by the system").OrderBy(c => c.Key, StringComparer.Ordinal), Theme("dark").OrderBy(c => c.Key, StringComparer.Ordinal));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void The_border_of_a_field_can_be_seen_on_every_background(string theme)
    {
        var colours = Theme(theme);

        foreach (var background in Backgrounds)
        {
            // --danger is the border of a wrong value, --accent the one of a chosen box.
            foreach (var border in new[] { "--control", "--danger", "--accent" })
            {
                AssertContrast(colours, border, background, 3);
            }
        }
        // The mark in a chosen box, also in one that cannot be changed.
        AssertContrast(colours, "--accent-text", "--accent", 3);
        AssertContrast(colours, "--accent-text", "--control", 3);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void Coloured_text_can_be_read_on_every_background(string theme)
    {
        var colours = Theme(theme);

        foreach (var background in Backgrounds)
        {
            foreach (var text in new[] { "--text", "--muted", "--accent", "--danger", "--success", "--info" })
            {
                AssertContrast(colours, text, background, 4.5);
            }
        }
        AssertContrast(colours, "--accent-text", "--accent", 4.5);
    }

    [Fact]
    public void Every_background_of_the_stylesheet_is_one_of_those()
    {
        // What a field is filled with when it is chosen, a button's and a bar's own colours: nothing with a border or grey text stands on them.
        string[] fillings = ["--accent", "--accent-text", "--control", "--danger", "--success"];

        var used = Background().Matches(Css).Select(m => m.Groups[1].Value).Distinct().ToList();

        Assert.True(used.Count >= Backgrounds.Length, "The backgrounds were not found.");
        Assert.All(used, colour => Assert.Contains(colour, Backgrounds.Concat(fillings)));
        // And no colour that is no variable, which the other tests would not see.
        Assert.DoesNotMatch(@"(background|color)(-color)?: (#|rgb|hsl)", Css);
    }

    [Fact]
    public void Everything_that_can_be_filled_in_has_that_border_and_nothing_makes_it_paler()
    {
        var rules = Rule().Matches(Css).Select(m => (Selectors: m.Groups[1].Value.Trim().Split(',').Select(s => s.Trim()).ToList(), Body: m.Groups[2].Value)).ToList();
        Assert.Contains(rules, rule => rule.Selectors.SequenceEqual(["input", "select", "textarea"]) && rule.Body.Contains("border: 1px solid var(--control);", StringComparison.Ordinal));
        // The browser's own boxes have a border of their own, which these colours do not reach.
        Assert.Contains(rules, rule => rule.Selectors.SequenceEqual(["input[type=\"checkbox\"]", "input[type=\"radio\"]"]) && rule.Body.Contains("appearance: none;", StringComparison.Ordinal));

        var fields = rules.Where(rule => rule.Selectors.Any(s => Field().IsMatch(s))).ToList();
        Assert.True(fields.Count > 10, "The rules for fields were not found.");
        Assert.All(fields.SelectMany(rule => Border().Matches(rule.Body)), border =>
            Assert.Matches(@"var\(--(control|danger|accent)\)", border.Value));
        // Only a button that cannot be pressed is paler, and the cursor of the text that is being written blinks.
        Assert.All(rules.Where(rule => Regex.IsMatch(rule.Body, @"opacity: (?!1;)")), rule =>
            Assert.All(rule.Selectors, selector => Assert.Matches(@"btn(:disabled|\[aria-disabled=.true.\])$|^50%$", selector)));
        // Dividers and cards stay as quiet as they were.
        Assert.Contains(rules, rule => rule.Selectors.SequenceEqual([".card"]) && rule.Body.Contains("var(--border)", StringComparison.Ordinal));
    }

    // The last part of a selector is a field, by its tag with whatever classes, attributes or states, or by one of the classes only fields have.
    [GeneratedRegex(@"(^|[\s>(,])(input|select|textarea)(\.[\w-]+|\[[^\]]*\]|:(?!:)[\w-]+|\))*$|\.(invite-link|code-input|input-short)$")]
    private static partial Regex Field();

    [GeneratedRegex(@"background(?:-color)?: [^;]*?var\((--[\w-]+)\)")]
    private static partial Regex Background();

    [GeneratedRegex(@"border(-color)?: [^;]+;")]
    private static partial Regex Border();
}
