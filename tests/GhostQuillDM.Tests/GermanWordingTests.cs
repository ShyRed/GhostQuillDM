using System.Text.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Export;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// One German word per thing (#134) in the texts people read: the UI's dictionary, the ready-made story ideas and the export's own lines. The words
/// that were given up stand in <c>CONTEXT.md</c>, "German words". Also that a text with a number has a form for exactly one.
/// </summary>
public sealed partial class GermanWordingTests
{
    /// <summary>The texts that mean something else by a given-up word, with that word.</summary>
    private static readonly Dictionary<string, string> Exceptions = new()
    {
        ["users.actions"] = "Aktion", // the buttons beside a user, not what a character does
    };

    private static readonly Dictionary<string, string> German = Dictionary("de");
    private static readonly Dictionary<string, string> English = Dictionary("en");

    [Fact]
    public void No_german_text_brings_back_a_word_that_was_given_up()
    {
        var words = GivenUp();
        Assert.Contains("Figur", words);
        Assert.Contains("um Beitritt", words);

        var found = German.Concat(StoryIdeas())
            .SelectMany(text => words.Where(word => Uses(text.Value, word)).Select(word => (text.Key, Word: word, text.Value)))
            .ToList();

        Assert.Empty(found.Where(f => Exceptions.GetValueOrDefault(f.Key) != f.Word).Select(f => $"{f.Key}: \"{f.Word}\" in \"{f.Value}\""));
        // An exception nobody needs any more goes.
        Assert.Equal(Exceptions.Keys.Order(), found.Select(f => f.Key).Distinct().Order());
    }

    [Theory]
    [InlineData("Deine Figur ist tot.", "Figur", true)]
    [InlineData("Alle Figuren", "Figur", true)]
    [InlineData("Die Konfiguration", "Figur", false)]
    [InlineData("Eine Fraktion", "Aktion", false)]
    [InlineData("Benutzer", "Nutzer", false)]
    [InlineData("Verdichtete Handlung", "verdicht", true)]
    public void A_given_up_word_is_found_where_a_word_begins_with_it(string text, string word, bool found) => Assert.Equal(found, Uses(text, word));

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void The_export_words_the_storys_lines_as_the_app_does(string language)
    {
        var texts = language == "de" ? German : English;
        var at = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero);
        var id = 0;
        ExportFeedEvent Event(string type, object data) => new(++id, type, JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web), at);
        string Text(string key, params (string Name, object Value)[] vars) =>
            vars.Aggregate(texts[key], (text, v) => text.Replace($"{{{v.Name}}}", v.Value.ToString(), StringComparison.Ordinal));
        (ExportFeedEvent Event, string Line)[] lines =
        [
            (Event("player_joined", new { username = "carol" }), Text("story.playerJoined", ("name", "carol"))),
            (Event("player_left", new { username = "carol" }), Text("story.playerLeft", ("name", "carol"))),
            (Event("player_left", new { username = "carol", kicked = true }), Text("story.playerKicked", ("name", "carol"))),
            (Event("player_left", new { username = "carol", deleted = true }), Text("story.playerDeleted", ("name", "carol"))),
            (Event("character_joined", new { name = "Brann", player = "carol" }), Text("story.characterJoined", ("name", "Brann"), ("player", "carol"))),
            (Event("character_joined", new { name = "Brann", player = "carol", replaces = "Nell" }),
                Text("story.characterReplaces", ("name", "Brann"), ("player", "carol"), ("dead", "Nell"))),
            (Event("character_status", new { name = "Brann", status = "npc" }), Text("story.characterNpc", ("name", "Brann"))),
            (Event("character_status", new { name = "Brann", status = "written_out" }), Text("story.characterWrittenOut", ("name", "Brann"))),
            (Event("character_died", new { name = "Mira" }), Text("story.characterDied", ("name", "Mira"))),
            (Event("codex_changed", new { entry = "card", name = "Eldmoor" }), Text("story.codexCard", ("name", "Eldmoor"))),
            (Event("codex_changed", new { entry = "chapter", firstRound = 3, lastRound = 5 }), Text("story.codexChapter", ("first", 3), ("last", 5))),
            (Event("codex_changed", new { entry = "chapter", firstRound = 3, lastRound = 3 }), Text("story.codexChapter.one", ("first", 3))),
            (Event("codex_changed", new { entry = "synopsis" }), Text("story.codexSynopsis")),
            (Event("codex_changed", new { }), Text("story.codexChanged")),
        ];
        var story = MarkdownExportTests.Story(feed: [.. lines.Select(l => l.Event)]);

        var markdown = MarkdownStory.Render(story with { Adventure = story.Adventure with { Language = language } });

        Assert.Equal(lines.Select(l => $"*{l.Line}*"),
            markdown.Split('\n').Where(line => line.StartsWith('*') && line.EndsWith('*')).TakeLast(lines.Length));
    }

    [Fact]
    public void Every_text_with_a_form_for_one_has_the_plural_too_and_every_plural_a_script_uses_has_both()
    {
        var singular = German.Keys.Where(key => key.EndsWith(".one", StringComparison.Ordinal)).Select(key => key[..^4]).ToHashSet(StringComparer.Ordinal);
        Assert.Subset(German.Keys.ToHashSet(StringComparer.Ordinal), singular);

        var used = Directory.EnumerateFiles(Path.Join(BrowserModules.WwwRoot(), "js"), "*.js", SearchOption.AllDirectories)
            .SelectMany(file => PluralKey().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            // The units of the turn deadline: their keys are made from the unit's name.
            .Concat(["deadline.unit.day", "deadline.unit.hour", "deadline.unit.minute"]);
        Assert.Equal(singular.Order(StringComparer.Ordinal), used.Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("en", "plural('chapter.open', 1, { number: 1, from: 0, rounds: 1 })", "Chapter 1 began with round 0: 1 round so far.")]
    [InlineData("en", "plural('chapter.open', 2, { number: 1, from: 0, rounds: 2 })", "Chapter 1 began with round 0: 2 rounds so far.")]
    [InlineData("de", "plural('chapter.open', 1, { number: 1, from: 0, rounds: 1 })", "Kapitel 1 begann mit Runde 0: bisher 1 Runde.")]
    [InlineData("de", "plural('chapter.open', 0, { number: 1, from: 0, rounds: 0 })", "Kapitel 1 begann mit Runde 0: bisher 0 Runden.")]
    [InlineData("de", "plural('adventures.requestsWaiting', 1, { count: 1 })", "1 wartet auf Beitritt")]
    [InlineData("de", "plural('adventures.requestsWaiting', 3, { count: 3 })", "3 warten auf Beitritt")]
    [InlineData("de", "chapterRounds(3, 3)", "Runde 3")]
    [InlineData("en", "chapterRounds(3, 5)", "rounds 3–5")]
    public void A_number_and_its_noun_agree(string language, string expression, string expected)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.SetValue("json", File.ReadAllText(DictionaryFile(language)));
        engine.Execute("globalThis.document = { documentElement: {} }; globalThis.fetch = async () => ({ ok: true, json: async () => JSON.parse(json) });");
        engine.Modules.Add("harness",
            $"import {{ chapterRounds, plural, setLanguage }} from './js/i18n.js'; export const said = setLanguage('{language}').then(() => {expression});");

        Assert.Equal(expected, engine.Modules.Import("harness").Get("said").UnwrapIfPromise().AsString());
    }

    /// <summary>Whether a word of the text begins with <paramref name="word"/>, whatever its case: that covers the inflected forms.</summary>
    private static bool Uses(string text, string word) => Regex.IsMatch(text, $@"\b{Regex.Escape(word)}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The last column of the table "German words" in <c>CONTEXT.md</c>.</summary>
    private static List<string> GivenUp()
    {
        var context = File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "..", "..", "..", "CONTEXT.md"));
        return [.. context[context.IndexOf("## German words", StringComparison.Ordinal)..].Split('\n')
            .Where(line => line.StartsWith('|')).Skip(2)
            .SelectMany(line => line.Trim().Trim('|').Split('|')[^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct()];
    }

    /// <summary>Every text of the ready-made German ideas and suggestions, by where it stands.</summary>
    private static Dictionary<string, string> StoryIdeas()
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.SetValue("ideas", engine.Modules.Import("./js/story-ideas.js").Get("STORY_IDEAS"));
        using var german = JsonDocument.Parse(engine.Evaluate("JSON.stringify(ideas.de)").AsString());
        var texts = new Dictionary<string, string>();
        void Collect(string path, JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        Collect($"{path}.{property.Name}", property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var (i, item) in value.EnumerateArray().Index())
                    {
                        Collect($"{path}[{i}]", item);
                    }
                    break;
                default:
                    texts[path] = value.GetString()!;
                    break;
            }
        }
        Collect("story-ideas", german.RootElement);
        return texts;
    }

    private static string DictionaryFile(string language) => Path.Join(BrowserModules.WwwRoot(), "i18n", $"{language}.json");

    private static Dictionary<string, string> Dictionary(string language) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(DictionaryFile(language)))!;

    /// <summary>A text looked up by a number with a literal key: <c>plural('chapter.open', …)</c>.</summary>
    [GeneratedRegex(@"\bplural\('([A-Za-z0-9_.]+)'")]
    private static partial Regex PluralKey();
}
