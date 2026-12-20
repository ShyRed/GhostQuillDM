using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace GhostQuillDM.Turns;

/// <summary>
/// The DM prompt templates (docs/spec.md §6, ADR-0009): one complete set per adventure language, embedded in the executable as
/// <c>prompts/&lt;language&gt;/&lt;name&gt;.txt</c>, with the instructions written in that language. A template holds
/// <c>{{placeholder}}</c>s; rendering replaces each with its value and nothing else, so the same values always give the same text
/// (no timestamps, no culture-dependent formatting).
/// </summary>
public static partial class PromptTemplates
{
    private const string Prefix = "prompts/";

    /// <summary>Templates by language, then by name.</summary>
    private static readonly FrozenDictionary<string, FrozenDictionary<string, string>> Sets = Load();

    /// <summary>The template names of a language, sorted.</summary>
    public static IReadOnlyList<string> Names(string language) => [.. SetOf(language).Keys.Order(StringComparer.Ordinal)];

    /// <summary>The distinct placeholders of a template, sorted.</summary>
    public static IReadOnlyList<string> Placeholders(string language, string name) =>
        [.. PlaceholderPattern().Matches(Template(language, name)).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// The template with every placeholder replaced by its value. A placeholder without a value, or an unknown language or
    /// template, throws <see cref="KeyNotFoundException"/>: a prompt with a hole in it must never reach the model.
    /// </summary>
    public static string Render(string language, string name, IReadOnlyDictionary<string, string> values) =>
        PlaceholderPattern().Replace(Template(language, name), m => values.TryGetValue(m.Groups[1].Value, out var value)
            ? value
            : throw new KeyNotFoundException($"Template {language}/{name} needs a value for '{m.Groups[1].Value}'."));

    /// <summary>A template without placeholders, e.g. a fixed phrase.</summary>
    public static string Text(string language, string name) => Render(language, name, FrozenDictionary<string, string>.Empty);

    private static string Template(string language, string name) =>
        SetOf(language).TryGetValue(name, out var template)
            ? template
            : throw new KeyNotFoundException($"There is no prompt template {language}/{name}.");

    private static FrozenDictionary<string, string> SetOf(string language) =>
        Sets.TryGetValue(language, out var set) ? set : throw new KeyNotFoundException($"There are no prompt templates for '{language}'.");

    private static FrozenDictionary<string, FrozenDictionary<string, string>> Load()
    {
        var assembly = typeof(PromptTemplates).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".txt", StringComparison.Ordinal))
            .Select(n =>
            {
                var path = n[Prefix.Length..^".txt".Length].Split('/');
                using var stream = assembly.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream);
                // One line ending everywhere, and no trailing line break, so a checkout with CRLF renders the same prompts.
                return (Language: path[0], Name: path[1], Text: reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n'));
            })
            .GroupBy(t => t.Language, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.ToFrozenDictionary(t => t.Name, t => t.Text, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [GeneratedRegex(@"\{\{([A-Za-z]+)\}\}")]
    private static partial Regex PlaceholderPattern();
}
