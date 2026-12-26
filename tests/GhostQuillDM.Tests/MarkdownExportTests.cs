using System.Text.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Export;
using Markdig;

namespace GhostQuillDM.Tests;

/// <summary>
/// The Markdown story's text as a viewer renders it (#26, ADR-0031): player, DM and host text keeps exactly the app's Markdown subset (paragraphs
/// with their line breaks, bold, italic, lists and quotes, spec §8) and everything else stays literal text. Rendered with Markdig, a CommonMark
/// renderer, both as core CommonMark with raw HTML allowed and with GitHub's extensions (autolinks, tables, strikethrough), so no viewer turns a
/// player's text into raw HTML, an image, a link, a heading, a rule or a code block, and the story's own headings stay its structure.
/// </summary>
public sealed partial class MarkdownExportTests
{
    private static readonly MarkdownPipeline CommonMark = new MarkdownPipelineBuilder().Build();
    private static readonly MarkdownPipeline Extended = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    /// <summary>The tags the story may render as: its own headings and the app's subset.</summary>
    private static readonly HashSet<string> Allowed = ["h1", "h2", "h3", "p", "blockquote", "ul", "ol", "li", "strong", "em", "br"];

    [GeneratedRegex(@"<(/?)([a-zA-Z][a-zA-Z0-9]*)([^>]*)>")]
    private static partial Regex Tag();

    [GeneratedRegex("^ id=\"[^\"]*\"$")]
    private static partial Regex HeadingId();

    private static readonly DateTimeOffset At = new(2026, 12, 21, 9, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// An English adventure of one chapter: the opening narrates <paramref name="opening"/>, Mira's action in round 1 is <paramref name="action"/>
    /// and round 1's DM turn <paramref name="narration"/>; round 2's turn closes the story.
    /// </summary>
    internal static AdventureExport Story(string opening = "The tide turns.", string action = "Mira acts.", string narration = "It happens.",
        string title = "The Sunken Crown", string character = "Mira", string premise = "A kingdom rises.", List<ExportFeedEvent>? feed = null,
        List<ExportRound>? rounds = null)
    {
        ExportAttempt Done(string text) => new(1, "generated", false, "done", text, null, [], null, null, null, "stop", null, null, [], At, At);
        ExportAction Act(string text) => new(1, 1, character, "action", text, "none", null, null, At, At);
        return new AdventureExport(AdventureExport.FormatName, AdventureExport.CurrentVersion, At,
            new ExportAdventure(1, title, "active", "en", "alice", premise, "Fantasy", "", "", "", "heroic", ["Agility"], -2, 3, 10, 4, null, null, At, null),
            [], [new ExportCharacter(1, character, "Cartographer", "", "", [], 10, 10, false, false, [], [], "", "playing", "bob", null, null, null, null, null, At, At)],
            null,
            rounds ??
            [
                new ExportRound(0, At, 0, null, 1, At, [], [], [Done(opening)]),
                new ExportRound(1, At, 0, null, 1, At, [Act(action)], [], [Done(narration)]),
                new ExportRound(2, At, 0, null, null, null, [Act("Mira waits.")], [], [Done("THE-END")]),
            ],
            new ExportMemory([], [], [], [], [], [], []), feed ?? [], new ExportUsage(0, 0, 0, 0, 0));
    }

    /// <summary>The story as both renderers make it, after checking that it holds only the allowed tags, none with an attribute.</summary>
    private static string Rendered(AdventureExport story)
    {
        var markdown = MarkdownStory.Render(story);
        var html = "";
        foreach (var pipeline in new[] { CommonMark, Extended })
        {
            html = Markdown.ToHtml(markdown, pipeline);
            foreach (Match tag in Tag().Matches(html))
            {
                Assert.True(Allowed.Contains(tag.Groups[2].Value.ToLowerInvariant()), $"<{tag.Groups[2].Value}> in:\n{html}\nfrom:\n{markdown}");
                // GitHub's extensions give the story's own headings an id to link to; nothing else has an attribute.
                var attributes = tag.Groups[2].Value.StartsWith('h') ? HeadingId().Replace(tag.Groups[3].Value, "") : tag.Groups[3].Value;
                Assert.True(attributes.Trim() is "" or "/", $"attributes in {tag.Value}:\n{html}");
            }
            // The story's own headings, and no other: the title, the characters, the chapter, the opening and the two rounds.
            Assert.Equal(["h1", "h2", "h2", "h3", "h3", "h3"], Tag().Matches(html).Where(t => t.Groups[1].Value.Length == 0 && t.Groups[2].Value.StartsWith('h'))
                .Select(t => t.Groups[2].Value));
        }
        return html;
    }

    [Theory]
    [InlineData(@"\<img src=x onerror=alert(1)>")]
    [InlineData(@"\\<b>bold</b>")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("&lt;script&gt; &#60;img&#62;")]
    public void Raw_html_never_starts_in_narration_actions_titles_names_or_the_premise(string text)
    {
        foreach (var html in new[]
        {
            Story(narration: $"Before {text} after."), Story(action: $"Mira says {text} loudly."), Story(title: $"Crown {text}"),
            Story(character: $"Mira {text}"), Story(premise: $"Rises {text}."), Story(narration: text), Story(action: text),
        }.Select(Rendered))
        {
            Assert.DoesNotContain("<img", html);
            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("<b>", html);
        }
    }

    [Fact]
    public void A_backslash_before_an_angle_bracket_stays_a_backslash()
    {
        var markdown = MarkdownStory.Render(Story(narration: @"A \<img src=x> and \\<b>."));

        Assert.Contains(@"A \\\<img src\=x> and \\\\\<b>.", markdown);
        Assert.Contains(@"<p>A \&lt;img src=x&gt; and \\&lt;b&gt;.</p>", Markdown.ToHtml(markdown, CommonMark));
    }

    [Theory]
    [InlineData("![](https://tracker.example/p.png)")]
    [InlineData("[the map](https://evil.example)")]
    [InlineData("[the map][1]\n\n[1]: https://evil.example")]
    [InlineData("<https://evil.example>")]
    [InlineData("https://evil.example/path")]
    [InlineData("www.evil.example")]
    [InlineData("bob@evil.example")]
    [InlineData("mailto:bob@x.example")]
    [InlineData("Write to MAILTO:bob@x.example now.")]
    [InlineData("tel:123")]
    [InlineData("xmpp:mira@x.example")]
    [InlineData("ftp://files.example/map")]
    public void Images_and_links_stay_text(string text)
    {
        foreach (var html in new[] { Story(narration: text), Story(action: text), Story(title: text), Story(character: text) }.Select(Rendered))
        {
            Assert.DoesNotContain("<a", html);
            Assert.DoesNotContain("<img", html);
        }
    }

    [Theory]
    [InlineData("The door closes.\n---\nMorning comes.")]
    [InlineData("Ende\n===")]
    [InlineData("---")]
    [InlineData("***")]
    [InlineData("___")]
    [InlineData("* * *")]
    [InlineData("# The boss")]
    [InlineData("### Round 9")]
    [InlineData("## Chapter 7\nA new chapter, says the DM.")]
    [InlineData("| a | b |\n|---|---|\n| c | d |")]
    [InlineData("    indented code")]
    [InlineData("~~struck~~")]
    public void Headings_rules_tables_and_code_blocks_never_form(string text)
    {
        foreach (var html in new[] { Story(narration: text), Story(action: text), Story(opening: text), Story(premise: text) }.Select(Rendered))
        {
            Assert.DoesNotContain("<hr", html);
            Assert.DoesNotContain("<table", html);
            Assert.DoesNotContain("<pre", html);
            Assert.DoesNotContain("<del", html);
        }
    }

    [Theory]
    [InlineData("```\nlet the code begin")]
    [InlineData("~~~\nlet the code begin")]
    [InlineData("Some `<b>code</b>` here.")]
    public void An_unclosed_fence_or_a_code_span_swallows_nothing(string text)
    {
        var html = Rendered(Story(opening: text));

        Assert.DoesNotContain("<code", html);
        Assert.DoesNotContain("<pre", html);
        // The later rounds are still there, under their own headings.
        Assert.Contains(">Round 2</h3>", html);
        Assert.Contains("THE-END", html);
    }

    [Fact]
    public void The_apps_subset_is_kept_bold_italic_lists_quotes_and_line_breaks()
    {
        var html = Rendered(Story(narration: "The **dragon** is *awake*, __truly__ _awake_.\nIt stirs.\n\n- a gate\n- a path\n\n1. first\n2. second\n\n> Who dares?"));

        Assert.Contains("<p>The <strong>dragon</strong> is <em>awake</em>, <strong>truly</strong> <em>awake</em>.<br />\nIt stirs.</p>", html);
        Assert.Contains("<ul>\n<li>a gate</li>\n<li>a path</li>\n</ul>", html);
        Assert.Contains("<ol>\n<li>first</li>\n<li>second</li>\n</ol>", html);
        Assert.Contains("<blockquote>\n<p>Who dares?</p>\n</blockquote>", html);
    }

    [Fact]
    public void An_action_is_a_quote_led_by_its_character_and_keeps_its_own_lists_and_line_breaks()
    {
        var html = Rendered(Story(action: "I climb.\nCarefully.\n\n- rope\n- hook"));

        Assert.Contains("<blockquote>\n<p><strong>Mira:</strong> I climb.<br />\nCarefully.</p>\n<ul>\n<li>rope</li>\n<li>hook</li>\n</ul>\n</blockquote>", html);
        // An action that starts with a list gets its character's name as a line of its own.
        Assert.Contains("<blockquote>\n<p><strong>Mira:</strong></p>\n<ul>\n<li>rope</li>", Rendered(Story(action: "- rope\n- hook")));
    }

    /// <summary>
    /// Extensions of the viewers a story is shared into (GitHub, Obsidian, VS Code; Markdig's advanced pipeline renders most of them): highlights,
    /// insertions, superscripts and math stay text, and so do Obsidian's hidden <c>%%</c> comments.
    /// </summary>
    [Theory]
    [InlineData("a ==mark== b", "==mark==")]
    [InlineData("x ++ins++ y", "++ins++")]
    [InlineData("a^b^c", "a^b^c")]
    [InlineData("E is $$y$$ here", "$$y$$")]
    [InlineData("costs $x$ and $5", "$x$ and $5")]
    [InlineData("a %%hidden%% b", "%%hidden%%")]
    [InlineData("H~2~O", "H~2~O")]
    public void Viewer_extensions_stay_text(string text, string literal)
    {
        foreach (var html in new[] { Story(narration: text), Story(action: text), Story(title: text), Story(character: text) }.Select(Rendered))
        {
            foreach (var tag in new[] { "<a", "<mark", "<ins", "<sup", "<sub", "<span", "<math", "<del" })
            {
                Assert.DoesNotContain(tag, html);
            }
            Assert.Contains(literal, html);
        }
    }

    [Fact]
    public void Plain_text_reads_as_written()
    {
        var html = Rendered(Story(narration: "Mira's map (old, torn): 3 roads; 50% fog! Is it \"north\"? A+B=C, a_b and 2*3."));

        Assert.Contains("<p>Mira's map (old, torn): 3 roads; 50% fog! Is it &quot;north&quot;? A+B=C, a_b and 2*3.</p>", html);
        // The file itself reads too: ordinary punctuation gets no backslash, only what could be markup.
        Assert.Contains("Mira's map (old, torn): 3 roads; 50% fog! Is it \"north\"? A+B\\=C, a\\_b and 2\\*3. At 12:30, note: done.",
            MarkdownStory.Render(Story(narration: "Mira's map (old, torn): 3 roads; 50% fog! Is it \"north\"? A+B=C, a_b and 2*3. At 12:30, note: done.")));
    }

    [Fact]
    public void A_round_with_nothing_to_show_gets_no_heading()
    {
        ExportAttempt Failed() => new(1, "generated", false, "failed", "", "http_error", [], null, null, null, null, null, null, [], At, At);
        var markdown = MarkdownStory.Render(Story(rounds: [new ExportRound(0, At, 0, null, null, null, [], [], [Failed()])]));

        Assert.DoesNotContain("### Opening", markdown);
        Assert.DoesNotContain("## Chapter", markdown);
    }

    [Fact]
    public void The_storys_public_lines_of_the_cast_and_the_codex_go_with_the_round_they_happened_in()
    {
        static ExportFeedEvent Event(long id, string type, object data) =>
            new(id, type, JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web), At);
        var feed = new List<ExportFeedEvent>
        {
            Event(1, "dm_turn", new { round = 0, attempt = 1, text = "The tide turns." }),
            Event(2, "player_joined", new { userId = 3, username = "carol" }),
            Event(3, "character_joined", new { characterId = 2, name = "Brann", player = "carol", round = 1 }),
            Event(4, "dm_turn_started", new { round = 1, attempt = 1 }),
            Event(5, "codex_changed", new { entry = "card", name = "Jörg" }),
            Event(6, "codex_changed", new { }),
            Event(7, "player_left", new { userId = 3, username = "carol", kicked = true, characterName = "Brann", status = "npc" }),
            Event(8, "dm_turn_started", new { round = 2, attempt = 1 }),
            Event(9, "character_died", new { characterId = 1, name = "Mira" }),
            Event(10, "ooc", new { author = "bob", text = "OOC-TEXT" }),
        };

        var markdown = MarkdownStory.Render(Story(feed: feed));

        var at = 0;
        foreach (var part in new[]
        {
            "### Round 1\n", "*carol joined the adventure.*", "*Brann joins the party, played by carol.*", "> **Mira:**",
            "### Round 2\n", "*The host updated Jörg in the Codex.*", "*The host updated the Codex.*",
            "*carol was kicked out of the adventure. Brann stays in the story as an NPC.*", "THE-END", "*Mira has died.*",
        })
        {
            var found = markdown.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"\"{part}\" is missing after {at} in:\n{markdown}");
            at = found + part.Length;
        }
        Assert.DoesNotContain("OOC-TEXT", markdown);
    }

    [Theory]
    [InlineData("The Sunken Crown", "the-sunken-crown.md", null)]
    [InlineData("Die Höhle des Drachen – Teil 2!", "die-hoehle-des-drachen-teil-2.md", "die-höhle-des-drachen-teil-2.md")]
    [InlineData("Été à Paris", "ete-a-paris.md", "été-à-paris.md")]
    [InlineData("Тёмный лес", "adventure-7.md", "тёмный-лес.md")]
    [InlineData("***", "adventure-7.md", null)]
    public void The_download_is_named_after_the_title_in_ascii_and_in_its_own_letters(string title, string ascii, string? unicode)
    {
        var (name, nameStar) = ExportService.FileNames(title, 7, "md");

        Assert.Equal((ascii, unicode), (name, nameStar));
    }
}
