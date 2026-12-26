using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Adventures;
using GhostQuillDM.Export;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// One German word per thing (#134) in the texts people read: the UI's dictionary, the ready-made story ideas, the export's own words and the default
/// attributes. The words that were given up stand in <c>CONTEXT.md</c>, "German words". Also that a text with a number has a form for exactly one.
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

    /// <summary>What only looks like a given-up word: it is taken out of a text before the words are looked for.</summary>
    [GeneratedRegex("""
        \{\w+\}                                                # a placeholder
        | [Kk]onfigur\w*                                        # Figur
        | \w*[Ss]pielerin(?!nen)\w+                             # Spielerin: "Spielerinventar"
        | \b(?:[Aa]m|[Zz]um|[Vv]or|[Nn]ach|[Bb]is|[Bb]eim|[Dd]as|[Dd]es|[Dd]em)\ Spielendes?\b   # Spielende: the end of the game
        | [Bb]enutzer                                           # Nutzer
        | \w*(?:[Ff]r|[Rr]e|[Ii]nter|[Rr]ed|[Tt]rans|tr)aktion           # Aktion: "Fraktion", "Reaktion", "Attraktion"
        | \b\w*(?:Finale[ns]?\b(?!\ \p{Lu})|\Bfinale[ns]?\b)   # final: "das große Finale", "Halbfinale", but not "Finale Runden"
        | [Ss]pielmechanik\w* | [Mm]echaniker\w*                # Mechanik
        | [Vv]erschleier\w*                                     # Schleier
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex LooksAlike();

    [Fact]
    public void No_german_text_brings_back_a_word_that_was_given_up()
    {
        var words = GivenUp(File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "..", "..", "..", "CONTEXT.md")));

        var found = German.Concat(StoryIdeas()).Concat(ServerWords())
            .SelectMany(text => words.Where(word => Uses(text.Value, word)).Select(word => (text.Key, Word: word, text.Value)))
            .ToList();

        var wrong = found.Where(f => Exceptions.GetValueOrDefault(f.Key) != f.Word).Select(f => $"{f.Key}: \"{f.Word}\" in \"{f.Value}\"").ToList();
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
        // An exception nobody needs any more goes.
        Assert.Equal(Exceptions.Keys.Order(), found.Select(f => f.Key).Distinct().Order());
    }

    [Theory]
    [InlineData("Figur", "Deine Figur ist tot.|Alle Figuren|Die Hauptfigur|eine Nichtspielerfigur", "Die Konfiguration|konfigurieren")]
    [InlineData("Spielerin", "eine Spielerin|alle Mitspielerinnen", "Das Spielerinventar|ein Spieler")]
    [InlineData("Spielende", "die spielende Person|drei Spielende|Mitspielende|den Spielenden", "Am Spielende gibt es Punkte|bis zum Spielende")]
    [InlineData("Nutzer", "Diese Nutzer|Endnutzer", "Benutzer|Neue Benutzernamen")]
    [InlineData("Aktion", "Letzte Aktion|Spieleraktion|Gruppenaktionen", "Eine Fraktion|Fraktionen|Ihre Reaktion|Interaktion|Attraktion|Transaktion|Redaktion")]
    [InlineData("final", "sobald sie final ist|jede finale Runde|Finale Runden", "Das große Finale|Das Halbfinale|des Finales")]
    [InlineData("Mechanik", "Die Mechaniken|Kampfmechanik", "Die Spielmechanik|Ein Mechaniker")]
    [InlineData("Schleier", "Die Schleier", "verschleiert")]
    [InlineData("verdicht", "Verdichtete Handlung|verdichten", "Der Verdacht")]
    [InlineData("auszuschreib", "um sie auszuschreiben", "um sie zu schreiben")]
    [InlineData("um Beitritt", "Er bittet um Beitritt", "Zum Beitritt brauchst du einen Code")]
    [InlineData("um den Beitritt", "Bitte um den Beitritt", "warum den Beitritt anfragen")]
    [InlineData("Tokenlimit", "Das Tokenlimit", "Die Token-Grenze")]
    public void A_given_up_word_is_found_in_its_forms_and_compounds_and_not_in_what_looks_alike(string word, string uses, string looksAlike)
    {
        Assert.All(uses.Split('|'), text => Assert.True(Uses(text, word), text));
        Assert.All(looksAlike.Split('|'), text => Assert.False(Uses(text, word), text));
    }

    private const string Table = "# X\n\n| a | b | Nope |\n\n## German words\n\nText.\n\n| Thing | German | Given up |\n| --- | --- | --- |\n| Player | Spieler | Spielerin, zu Boden |\n| Faction | Fraktion | |\n";

    [Fact]
    public void The_words_are_read_from_their_own_table_only() =>
        Assert.Equal(["Spielerin", "zu Boden"], GivenUp(Table + "\n## Later\n\n| Other | Heading |\n| --- | --- |\n| x | Charakter |\n"));

    [Theory]
    [InlineData("| User | Benutzer | Nutzer (außer im Protokoll) |")]
    [InlineData("| User | Benutzer | \"Nutzer\" |")]
    [InlineData("| User | Benutzer | Nutzer; Anwender |")]
    [InlineData("| User | Benutzer | Nutzer, |")]
    [InlineData("| User | Nutzer |")]
    [InlineData("| User | Benutzer | Nutzer | alt |")]
    public void A_row_that_cannot_be_understood_fails(string row) => Assert.Contains(row, Assert.Throws<FormatException>(() => GivenUp(Table + row + "\n")).Message);

    [Fact]
    public void A_missing_or_renamed_table_fails()
    {
        Assert.Throws<FormatException>(() => GivenUp("# X\n"));
        Assert.Throws<FormatException>(() => GivenUp(Table.Replace("Given up", "Notes", StringComparison.Ordinal)));
        Assert.Throws<FormatException>(() => GivenUp("## German words\n\nText.\n\n## Later\n\n| Thing | German | Given up |\n| --- | --- | --- |\n| a | b | c |\n"));
    }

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
    [InlineData("de", "chapterRounds(0, 2)", "Runden 0–2")]
    [InlineData("de", "chapterRounds(0, 0)", "nur die Eröffnung")]
    public void A_number_and_its_noun_agree(string language, string expression, string expected)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.SetValue("json", File.ReadAllText(DictionaryFile(language)));
        engine.Execute("globalThis.document = { documentElement: {} }; globalThis.fetch = async () => ({ ok: true, json: async () => JSON.parse(json) });");
        engine.Modules.Add("harness",
            $"import {{ chapterRounds, plural, setLanguage }} from './js/i18n.js'; export const said = setLanguage('{language}').then(() => {expression});");

        Assert.Equal(expected, engine.Modules.Import("harness").Get("said").UnwrapIfPromise().AsString());
    }

    /// <summary>
    /// Whether the text uses the given-up <paramref name="word"/>, whatever its case: one word also inside another, which covers its forms and compounds;
    /// two words only as they stand.
    /// </summary>
    private static bool Uses(string text, string word) =>
        Regex.IsMatch(LooksAlike().Replace(text, "…"), (word.Contains(' ') ? @"\b" : "") + Regex.Escape(word), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The last column of the table under "German words" in <paramref name="context"/>, the text of <c>CONTEXT.md</c>: the first table there and nothing
    /// after it. A row or cell that is not just words and commas throws, so that no word is lost unseen.
    /// </summary>
    private static List<string> GivenUp(string context)
    {
        var rows = context.ReplaceLineEndings("\n").Split('\n').SkipWhile(line => line != "## German words").Skip(1)
            .TakeWhile(line => !line.StartsWith('#')).SkipWhile(line => !line.StartsWith('|')).TakeWhile(line => line.StartsWith('|')).ToList();
        if (rows.Count < 3 || rows[0] != "| Thing | German | Given up |")
        {
            throw new FormatException("CONTEXT.md has no table \"Thing, German, Given up\" under \"German words\".");
        }
        return [.. rows.Skip(2).SelectMany(row =>
        {
            var cells = row.Trim().Split('|');
            var words = cells.Length == 5 ? cells[3].Trim() : "?";
            return words == "" ? [] : Words().IsMatch(words) ? words.Split(", ") : throw new FormatException($"Not understood in \"German words\": {row}");
        })];
    }

    [GeneratedRegex(@"^[\p{L}-]+( [\p{L}-]+)*(, [\p{L}-]+( [\p{L}-]+)*)*$")]
    private static partial Regex Words();

    /// <summary>What the server writes in German for people: every fixed word of the story export (<see cref="MarkdownStory"/>) and the default attributes.</summary>
    private static Dictionary<string, string> ServerWords()
    {
        var words = typeof(MarkdownStory).GetField("German", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var texts = words.GetType().GetProperties().Where(p => p.PropertyType == typeof(string)).ToDictionary(p => $"MarkdownStory.{p.Name}", p => (string)p.GetValue(words)!);
        Assert.Equal("Charaktere", texts["MarkdownStory.Characters"]);
        foreach (var (i, name) in AdventureRules.DefaultAttributes("de").Index())
        {
            texts[$"DefaultAttributes[{i}]"] = name;
        }
        return texts;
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
