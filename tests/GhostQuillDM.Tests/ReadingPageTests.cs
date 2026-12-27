using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The reading pages (#142, spec §8, ADR-0032): every chapter of the story on a page of its own, addressed by a round. The real web UI in a
/// <see cref="BrowserTab"/> against the real server, with long stories written straight into the feed (<see cref="ToldStory"/>).
/// </summary>
public sealed class ReadingPageTests : IAsyncLifetime
{
    private const string Adventure = "The Sunken Crown";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private readonly TaskCompletionSource _written = new();
    private Table _table = null!;

    public async Task InitializeAsync()
    {
        // The bible, the opening, and round 1's DM turn, which is being written until the test lets go of it.
        _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The tide turns."), Stream(Delta("Half a "), _written.Task, Delta("turn."), Finish(), "[DONE]")));
        await Speak("en");
        await _table.StartOk();
        await _table.WaitForPhaseAsync(1, "players");
    }

    public async Task DisposeAsync()
    {
        _written.TrySetResult();
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private async Task Speak(string language)
    {
        foreach (var user in new[] { _table.Admin, _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        }
    }

    private string Story(int round) => $"#/adventures/{_table.Id}/story/{round}";
    private string Feed => $"#/adventures/{_table.Id}/feed";

    private void Told(int from, int to, params (int First, int Last)[] chapters) => ToldStory.Write(_table, from, to, chapters);

    /// <summary>
    /// A stand-in for the layout: each round is 1,000 px high, the first one 500 px down the page, and what is scrolled into view gets to the top of the screen.
    /// </summary>
    private const string Layout = """
        const shownRounds = () => [...document.body.querySelectorAll('.turn')];
        const plainBox = Element.prototype.getBoundingClientRect;
        Element.prototype.getBoundingClientRect = function () {
          const at = shownRounds().indexOf(this);
          return at < 0 ? plainBox.call(this) : { top: 500 + 1000 * at - scrollY, bottom: 1500 + 1000 * at - scrollY, height: 1000 };
        };
        Element.prototype.scrollIntoView = function () { scrollY += this.getBoundingClientRect().top; };
        """;

    private BrowserTab Open(string hash, HttpClient? who = null, string before = "") => Open(hash, new SimulatedBrowser(who ?? _table.Bob), before);

    private BrowserTab Open(string hash, SimulatedBrowser browser, string before = "")
    {
        var tab = new BrowserTab(browser, hash, before: Layout + before);
        _tabs.Add(tab);
        return tab;
    }

    /// <summary>The rounds the page shows, in their order: 0 is the opening.</summary>
    private static List<int> Rounds(BrowserTab tab) => [.. tab.Run("return shownRounds().map((n) => n.attributes['aria-label'].replace(/^(Round|Runde) /, '').replace(/^(Opening|Eröffnung)$/, '0')).join(' ');")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => int.Parse(n, CultureInfo.InvariantCulture))];

    private static IEnumerable<int> From(int first, int last) => Enumerable.Range(first, last - first + 1);

    private static string Heading(BrowserTab tab) => tab.Run("return document.body.querySelector('h1').textContent;");

    /// <summary>The slices the page has asked for, by their query.</summary>
    private static string Asked(BrowserTab tab) => tab.Run("return requests.filter((r) => r.includes('/story?')).map((r) => r.split('?')[1]).join(' ');");

    /// <summary>Where the page's links with this label lead.</summary>
    private static string Links(BrowserTab tab, string label) => tab.Run($"return pressable({JsonSerializer.Serialize(label)}).map((n) => n.attributes.href).join(' ');");

    private static string ScrollY(BrowserTab tab) => tab.Run("return scrollY;");

    // ---- What a page shows

    [Theory]
    [InlineData("host")]
    [InlineData("player")]
    public void The_rounds_of_all_pages_together_are_the_story_each_round_once(string role)
    {
        Told(1, 48, (0, 11), (12, 24));
        var tab = Open(Story(0), role == "host" ? _table.Alice : _table.Bob);
        Assert.Equal(From(0, 11), Rounds(tab));
        Assert.Contains("The tide turns.", tab.Page);
        Assert.False(tab.Offers("Previous chapter"));

        var pages = new List<int>(Rounds(tab));
        var text = tab.Page;
        tab.Press("Next chapter", index: 1);
        Assert.Equal(Story(12), tab.Hash);
        Assert.Equal(From(12, 24), Rounds(tab));
        pages.AddRange(Rounds(tab));
        text += tab.Page;
        tab.Press("Next chapter");
        // The open chapter comes in parts.
        Assert.Equal(From(25, 34), Rounds(tab));
        tab.Press("Show rounds 35–44");
        tab.Press("Show rounds 45–48");
        Assert.DoesNotContain("Show round", tab.Page);
        pages.AddRange(Rounds(tab));
        text += tab.Page;

        Assert.Equal(From(0, 48), pages);
        Assert.All(From(1, 48), round => Assert.Equal(2, text.Split($"Action {round}. The DM tells round {round}.").Length));
        // After the last chapter the way leads on to playing.
        Assert.False(tab.Offers("Next chapter"));
        tab.Press("On to Story & chat", index: 1);
        Assert.Equal(Feed, tab.Hash);
    }

    [Fact]
    public void A_page_names_its_chapter_with_its_rounds_and_the_adventure()
    {
        Told(1, 30, (0, 0), (1, 1), (6, 12), (14, 20));
        foreach (var (round, name) in new[]
        {
            (0, "Chapter 1, only the opening"), (1, "Chapter 2, round 1"),
            // The rounds between closed chapters, while a rebuild has not numbered them again.
            (3, "Rounds 2–5"), (13, "Round 13"),
            (15, "Chapter 4, rounds 14–20"), (30, "Chapter 5, rounds 21–30"),
        })
        {
            var tab = Open(Story(round));
            Assert.Equal((round, name), (round, Heading(tab)));
            Assert.Equal($"{name} · {Adventure} · GhostQuillDM", tab.Run("return document.title;"));
            Assert.Contains($"{name} {Adventure}", tab.Page);
        }
        ToldStory.Close(_table, (1, 5));
        Assert.Equal("Opening", Heading(Open(Story(0))));
    }

    [Fact]
    public async Task In_german_it_reads_as_german()
    {
        await Speak("de");
        Told(1, 27, (0, 11));
        ToldStory.Start(_table, 28);

        var tab = Open(Story(12));
        Assert.Equal("Kapitel 2, Runden 12–28", Heading(tab));
        Assert.Equal(Story(0), Links(tab, "Vorheriges Kapitel").Split(' ')[0]);
        tab.Press("Runden 22–28 zeigen");

        Assert.Equal("Runden 22–28 stehen jetzt darunter.", tab.Heard());
        Assert.Contains("Der DM-Zug dieser Runde ist noch nicht da. Die Geschichte geht hier weiter: Geschichte & Chat", tab.Page);
        Assert.True(tab.Offers("Weiter zu Geschichte & Chat"));
        Assert.Contains("Runde 99 gibt es noch nicht", Open(Story(99)).Page);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("player")]
    public void It_is_for_reading_only(string role)
    {
        Told(1, 9, (0, 4));
        foreach (var round in new[] { 2, 9 })
        {
            var tab = Open(Story(round), role == "host" ? _table.Alice : _table.Bob);

            Assert.Equal("0", tab.Run("return [...document.getElementById('app').querySelectorAll('textarea, input, button')].filter((n) => shown(n) && !n.classes.has('copy-link')).length;"));
            Assert.Equal("0", tab.Run("return streams.length;"));
            Assert.DoesNotContain("Edit window", tab.Page);
            Assert.DoesNotContain("Message 9", tab.Page);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dm_turn_that_is_being_written_or_has_failed_is_not_shown_and_the_page_says_where_the_story_goes_on(bool failed)
    {
        Told(1, 5);
        ToldStory.Start(_table, 6, failed);

        var tab = Open(Story(6), _table.Alice);

        Assert.Equal(From(0, 6), Rounds(tab));
        Assert.Contains("Action 6. The DM turn of this round is not there yet. The story goes on here: Story & chat", tab.Page);
        Assert.DoesNotContain("lost in thought", tab.Page);
        Assert.False(tab.Offers("Retry"));
        Assert.Equal(2, tab.Page.Split("The story goes on here").Length);
        Assert.All(Links(tab, "Story & chat").Split(' '), link => Assert.Equal(Feed, link));
    }

    [Fact]
    public async Task Once_the_adventure_has_ended_a_round_that_was_never_written_promises_nothing()
    {
        Told(1, 5);
        ToldStory.Start(_table, 6, failed: true);
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();

        // The end closes a chapter in the background, so where the page starts is open.
        var tab = Open(Story(6));

        Assert.Contains("Action 6.", tab.Page);
        Assert.DoesNotContain("The story goes on here", tab.Page);
        Assert.Contains("The adventure is finished.", tab.Page);
    }

    [Fact]
    public async Task An_action_nobody_may_see_yet_is_on_no_page_until_its_rounds_dm_turn_starts()
    {
        const string marker = "UNSEEN-51f0c";
        await _table.HostPlaysAsync();
        await _table.ActOk(_table.Bob, 1, $"Mira steals the crown. {marker}");
        foreach (var who in new[] { _table.Bob, _table.Alice })
        {
            var tab = Open(Story(0), who);
            Assert.Equal([0], Rounds(tab));
            Assert.DoesNotContain(marker, tab.Page);
            Assert.Contains("There is no round 1 yet", Open(Story(1), who).Page);
        }

        await _table.ActOk(_table.Alice, 1, "Corin looks away.");

        var told = Open(Story(1), _table.Alice);
        Assert.Contains(marker, told.Page);
        // The DM is writing: not a word of that is here.
        Assert.DoesNotContain("Half a", told.Page);
        Assert.Contains("The story goes on here", told.Page);
        _written.SetResult();
        await _table.WaitForPhaseAsync(2, "players");
        Assert.Contains("Half a turn.", Open(Story(1), _table.Alice).Page);
    }

    // ---- Where it opens

    [Fact]
    public void It_opens_at_the_round_of_its_address_and_for_the_first_of_the_chapter_at_the_top()
    {
        Told(1, 24, (0, 11), (12, 24));
        var tab = Open("#/account");
        tab.Run("scrollTo(0, 5000);");

        tab.Hash = Story(15);
        Assert.Equal(("h3: Round 15", "3500"), (tab.Focused, ScrollY(tab)));
        Assert.Equal("chapterOf=15", Asked(tab));

        tab.Hash = Story(12);
        Assert.Equal(("h1: Chapter 2, rounds 12–24", "0"), (tab.Focused, ScrollY(tab)));

        // As the first page of the tab too: a link somebody has sent.
        var link = Open(Story(15));
        Assert.Equal(("h3: Round 15", "3500"), (link.Focused, ScrollY(link)));
    }

    [Theory]
    // By the size of the parts of a chapter: up to the round's own part, and nothing after it.
    [InlineData(34, "chapterOf=34", 34)]
    [InlineData(38, "chapterOf=38 chapterOf=25", 44)]
    [InlineData(97, "chapterOf=97 chapterOf=25 chapterOf=35 chapterOf=45 chapterOf=55 chapterOf=65 chapterOf=75 chapterOf=85", 97)]
    public void A_later_round_of_a_long_open_chapter_brings_the_parts_up_to_it(int round, string asked, int last)
    {
        Told(1, 97, (0, 11), (12, 24));

        var tab = Open(Story(round));

        Assert.Equal(asked, Asked(tab));
        Assert.Equal(From(25, last), Rounds(tab));
        Assert.Equal($"h3: Round {round}", tab.Focused);
        Assert.Equal($"{500 + (1000 * (round - 25))}", ScrollY(tab));
        Assert.Equal(last < 97, tab.Offers($"Show rounds {last + 1}–{last + 10}"));
    }

    [Theory]
    // The chapter closes with all its rounds, and before the round, each time between two answers.
    [InlineData(25, 48, "chapterOf=25", 25, 48)]
    [InlineData(25, 48, "chapterOf=35", 25, 48)]
    [InlineData(25, 39, "chapterOf=25", 40, 48)]
    [InlineData(25, 39, "chapterOf=35", 40, 48)]
    [InlineData(25, 34, "chapterOf=25", 35, 48)]
    public void A_chapter_that_closes_while_its_parts_are_loaded_neither_doubles_nor_loses_a_round(int first, int last, string beforeAsking, int shownFrom, int shownTo)
    {
        Told(1, 48, (0, 24));
        var tab = Open("#/account");
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/story?{beforeAsking}';");
        tab.Hash = Story(48);
        ToldStory.Close(_table, (0, 24), (first, last));

        tab.Run("release();");

        Assert.Equal(From(shownFrom, shownTo), Rounds(tab));
        Assert.Equal("h3: Round 48", tab.Focused);
    }

    // ---- More of a long chapter

    [Fact]
    public void The_next_part_comes_in_below_with_the_focus_on_its_first_round_and_adds_nothing_to_the_history()
    {
        Told(1, 48, (0, 24));
        var tab = Open("#/account");
        tab.Hash = Story(25);
        tab.Run("scrollTo(0, 9700); pressable('Show rounds 35–44')[0].focus();");

        tab.Press("Show rounds 35–44");

        Assert.Equal(From(25, 44), Rounds(tab));
        Assert.Equal(("h3: Round 35", "9700"), (tab.Focused, ScrollY(tab)));
        Assert.Equal("Rounds 35–44 are below now.", tab.Heard());
        tab.Run("history.back();");
        Assert.Equal("#/account", tab.Hash);
    }

    [Fact]
    public void What_was_announced_stays_through_a_change_of_the_language()
    {
        Told(1, 48, (0, 24));
        var tab = Open(Story(25));
        tab.Press("Show rounds 35–44");

        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");

        Assert.Equal("Rounds 35–44 are below now.", tab.Heard());
    }

    [Fact]
    public void Who_has_gone_elsewhere_on_the_page_while_a_part_was_loading_keeps_the_focus()
    {
        Told(1, 48, (0, 24));
        var tab = Open(Story(25));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/story?chapterOf=35';");
        tab.Press("Show rounds 35–44");
        tab.Run("pressable('Codex')[0].focus();");

        tab.Run("release();");

        Assert.Equal(From(25, 44), Rounds(tab));
        Assert.Equal("a: Codex", tab.Focused);
        Assert.Equal("Rounds 35–44 are below now.", tab.Heard());
    }

    [Fact]
    public void Pressing_again_while_a_part_is_loading_asks_for_nothing_more()
    {
        Told(1, 48, (0, 24));
        var tab = Open(Story(25));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/story?chapterOf=35';");
        tab.Press("Show rounds 35–44");

        tab.Press("Loading…");
        tab.Run("release();");

        Assert.Equal("chapterOf=25 chapterOf=35", Asked(tab));
        Assert.Equal(From(25, 44), Rounds(tab));
    }

    [Fact]
    public void The_text_stays_where_it_is_when_what_stands_above_it_gets_another_height_with_a_part()
    {
        Told(1, 50, (0, 24));
        // The way to the playing page takes a line more than the one to the next chapter, which is there once the chapter has closed.
        var tab = Open(Story(25), before: """
            const roundBox = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function () {
              const box = roundBox.call(this);
              if (!shownRounds().includes(this) || pressable('Next chapter').length > 0) return box;
              return { top: box.top + 52, bottom: box.bottom + 52, height: box.height };
            };
            """);
        tab.Run("scrollTo(0, 9752);");
        ToldStory.Close(_table, (0, 24), (25, 47));

        tab.Press("Show rounds 35–44");

        Assert.Equal("9700", ScrollY(tab));
    }

    [Fact]
    public void A_single_round_that_is_left_is_named()
    {
        Told(1, 35, (0, 24));
        var tab = Open(Story(25));

        tab.Press("Show round 35");

        Assert.Equal("Round 35 is below now.", tab.Heard());
        Assert.Equal(From(25, 35), Rounds(tab));
    }

    [Fact]
    public void A_chapter_that_has_closed_since_brings_its_rounds_whole_and_none_twice()
    {
        Told(1, 50, (0, 24));
        var tab = Open(Story(25));
        tab.Run("scrollTo(0, 9700);");
        ToldStory.Close(_table, (0, 24), (25, 47));

        tab.Press("Show rounds 35–44");

        Assert.Equal(From(25, 47), Rounds(tab));
        Assert.Equal("Chapter 2, rounds 25–47", Heading(tab));
        Assert.Equal("9700", ScrollY(tab));
        Assert.DoesNotContain("Show round", tab.Page);
        // There is a next one now.
        Assert.Equal($"{Story(48)} {Story(48)}", Links(tab, "Next chapter"));
    }

    [Theory]
    [InlineData(30, 31, 40)]
    [InlineData(34, 35, 44)]
    public void A_chapter_that_has_closed_before_the_next_part_leads_on_to_the_one_that_has_it(int closedAt, int first, int last)
    {
        Told(1, 50, (0, 24));
        var tab = Open("#/account");
        tab.Hash = Story(25);
        ToldStory.Close(_table, (0, 24), (25, closedAt));

        tab.Press("Show rounds 35–44");

        Assert.Equal(Story(35), tab.Hash);
        Assert.Equal(From(first, last), Rounds(tab));
        Assert.StartsWith("Chapter 3", Heading(tab), StringComparison.Ordinal);
        Assert.Equal(first == 35 ? "h1: Chapter 3, rounds 35–50" : "h3: Round 35", tab.Focused);
        // It took the place of the page in the history.
        tab.Run("history.back();");
        Assert.Equal("#/account", tab.Hash);
    }

    [Fact]
    public void A_very_long_closed_chapter_comes_in_parts_too()
    {
        Told(1, 231, (0, 229));
        var tab = Open(Story(0));
        Assert.Equal(From(0, 99), Rounds(tab));

        tab.Press("Show rounds 100–199");
        tab.Press("Show rounds 200–229");

        Assert.Equal(From(0, 229), Rounds(tab));
        var later = Open(Story(215));
        Assert.Equal("chapterOf=215 chapterOf=0 chapterOf=100", Asked(later));
        Assert.Equal(From(0, 229), Rounds(later));
    }

    [Fact]
    public void A_part_that_cannot_be_loaded_says_so_and_can_be_asked_for_again()
    {
        Told(1, 48, (0, 24));
        var tab = Open(Story(25));
        tab.Run("offline = true;");
        tab.Press("Show rounds 35–44");
        Assert.Contains("cannot be reached", tab.Page);
        Assert.Equal(From(25, 34), Rounds(tab));

        tab.Run("offline = false;");
        tab.Press("Show rounds 35–44");

        Assert.Equal(From(25, 44), Rounds(tab));
        Assert.DoesNotContain("cannot be reached", tab.Page);
    }

    [Fact]
    public void A_part_that_comes_after_the_page_was_left_does_nothing()
    {
        Told(1, 48, (0, 24));
        var tab = Open(Story(25));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/story?chapterOf=35';");
        tab.Press("Show rounds 35–44");
        tab.Hash = "#/account";

        tab.Run("release();");

        Assert.Equal("#/account", tab.Hash);
        Assert.Equal("", tab.Heard());
        Assert.StartsWith("h1: ", tab.Focused, StringComparison.Ordinal);
    }

    // ---- Addresses

    [Fact]
    public void A_link_to_a_round_finds_it_also_while_the_chapters_are_rebuilt_and_afterwards()
    {
        Told(1, 40, (0, 9), (10, 19), (20, 29));
        foreach (var (chapters, name, first, last) in new[]
        {
            (new[] { (0, 9), (10, 19), (20, 29) }, "Chapter 3, rounds 20–29", 20, 29),
            // The rebuild has dropped the chapters from round 10 on, and closes them again with other bounds.
            ([(0, 9)], "Chapter 2, rounds 10–40", 10, 29),
            ([(0, 9), (10, 14)], "Chapter 3, rounds 15–40", 15, 24),
            ([(0, 9), (10, 14), (15, 23)], "Chapter 3, rounds 15–23", 15, 23),
        })
        {
            ToldStory.Close(_table, chapters);

            var tab = Open(Story(21));

            Assert.Equal((name, "h3: Round 21"), (Heading(tab), tab.Focused));
            Assert.Equal(From(first, last), Rounds(tab));
            Assert.Contains("The DM tells round 21.", tab.Page);
        }
    }

    [Theory]
    [InlineData("en", "49", false, "There is no round 49 yet", "It may not have been played yet, or the link is wrong.")]
    [InlineData("de", "49", false, "Runde 49 gibt es noch nicht", "Vielleicht wurde sie noch nicht gespielt, oder der Link stimmt nicht.")]
    [InlineData("en", "99999999999", false, "There is no round 99999999999 yet", "It may not have been played yet, or the link is wrong.")]
    // No round will ever have a number that long, and the browser would not write it as it stands in the link.
    [InlineData("en", "999999999999999999999999", false, "There is no such round", "The link may be wrong.")]
    [InlineData("de", "999999999999999999999999", false, "Diese Runde gibt es nicht", "Vielleicht stimmt der Link nicht.")]
    // Nothing more will be played once the adventure has ended.
    [InlineData("en", "49", true, "There is no round 49", "The link may be wrong.")]
    [InlineData("de", "49", true, "Runde 49 gibt es nicht", "Vielleicht stimmt der Link nicht.")]
    public async Task A_round_that_does_not_exist_gets_a_message_with_ways_on(string language, string round, bool finished, string heading, string hint)
    {
        await Speak(language);
        Told(1, 48, (0, 24));
        if (finished)
        {
            _app.SetState(_table.Id, "finished");
        }

        var tab = Open($"#/adventures/{_table.Id}/story/{round}.");

        Assert.Equal(heading, Heading(tab));
        Assert.Equal($"{heading} · {Adventure} · GhostQuillDM", tab.Run("return document.title;"));
        Assert.EndsWith($"/story/{round}", tab.Hash, StringComparison.Ordinal);
        Assert.Contains(hint, tab.Page);
        Assert.Contains(Adventure, tab.Page);
        var (beginning, feed) = language == "de" ? ("Von Anfang an lesen", "Geschichte & Chat") : ("Read from the beginning", "Story & chat");
        Assert.Equal((Story(0), Feed), (Links(tab, beginning), Links(tab, feed)));
        tab.Press(beginning);
        Assert.Equal(From(0, 24), Rounds(tab));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task Before_the_story_has_begun_the_page_says_so(int round)
    {
        var waiting = (await _table.Alice.CreateAdventureOk()).Id;

        var tab = Open($"#/adventures/{waiting}/story/{round}", _table.Alice);

        Assert.Equal("The story has not begun yet", Heading(tab));
        Assert.False(tab.Offers("Read from the beginning"));
        Assert.True(tab.Offers("Story & chat"));
    }

    [Fact]
    public async Task Who_is_not_in_the_adventure_gets_the_same_answer_as_on_its_other_pages()
    {
        var (carol, _) = await _app.ActiveUser(_table.Admin, "carol");
        (await carol.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        foreach (var who in new[] { carol, _table.Admin })
        {
            var codex = Open($"#/adventures/{_table.Id}/codex", who).Page;
            Assert.Contains("Not found.", codex);
            Assert.Equal(codex, Open(Story(0), who).Page);
            Assert.Equal(codex, Open(Story(77), who).Page);
        }
    }

    [Fact]
    public async Task What_somebody_had_typed_goes_when_the_page_says_that_they_are_no_longer_in_the_adventure()
    {
        var tab = Open(Feed);
        tab.Type("action", "Mira hides the lantern.");
        tab.Hash = "#/account";
        Assert.Contains("Mira hides the lantern.", string.Join(' ', tab.SessionStorage.Values));
        (await _table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{_table.BobMe.Id}/kick", new { npc = false, block = false })).EnsureSuccessStatusCode();

        tab.Hash = Story(0);

        Assert.Contains("Not found.", tab.Page);
        Assert.DoesNotContain("Mira hides the lantern.", string.Join(' ', tab.SessionStorage.Values));
    }

    // ---- The ways there

    [Fact]
    public void The_story_so_far_leads_to_the_pages_and_adds_nothing_to_the_playing_page()
    {
        Told(1, 45, (0, 11), (12, 24));
        var tab = Open(Feed);
        tab.Unfold("The story so far");
        Assert.Equal(Story(0), Links(tab, "Read from the beginning"));
        Assert.Contains("What happened from 12 to 24.", tab.Page);

        tab.Press("Chapter 2 rounds 12–24");

        Assert.Equal(Story(12), tab.Hash);
        Assert.Equal(From(12, 24), Rounds(tab));
        tab.Run("history.back();");
        Assert.Equal(From(43, 45), Rounds(tab));
    }

    [Theory]
    [InlineData("en", "Read chapter 2")]
    [InlineData("de", "Kapitel 2 lesen")]
    public async Task Each_chapter_in_the_codex_leads_to_its_page(string language, string link)
    {
        await Speak(language);
        Told(1, 45, (0, 11), (12, 24));

        var tab = Open($"#/adventures/{_table.Id}/codex").Press(link);

        Assert.Equal(Story(12), tab.Hash);
        Assert.Equal(From(12, 24), Rounds(tab));
    }

    [Theory]
    [InlineData("en", "Read from the beginning")]
    [InlineData("de", "Von Anfang an lesen")]
    public async Task A_finished_adventure_offers_the_story_from_its_beginning_on_both_pages(string language, string link)
    {
        await Speak(language);
        string[] pages = [Feed, $"#/adventures/{_table.Id}"];
        Assert.All(pages, page => Assert.False(Open(page).Offers(link)));

        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();

        foreach (var who in new[] { _table.Alice, _table.Bob })
        {
            Assert.All(pages, page => Assert.Equal([0], Rounds(Open(page, who).Press(link))));
        }
    }

    // ---- The link to a round (#144)

    private const string Clipboard = "navigator.clipboard = { writeText: async (text) => { globalThis.copied = text; } };";

    private string Link(int round) => $"https://play.example/{Story(round)}";

    [Theory]
    [InlineData("en", "Copy link to the opening", "Copy link to round ", "Round ")]
    [InlineData("de", "Link zur Eröffnung kopieren", "Link zu Runde {0} kopieren", "Runde ")]
    public async Task Every_round_has_a_button_named_after_it_outside_of_its_heading(string language, string opening, string round, string heading)
    {
        await Speak(language);
        Told(1, 24, (0, 11));
        string Name(int number) => number == 0 ? opening : round.Contains("{0}", StringComparison.Ordinal) ? round.Replace("{0}", $"{number}", StringComparison.Ordinal) : $"{round}{number}";
        var tab = Open(Story(0));

        const string names = "return [...document.body.querySelectorAll('.copy-link')].map((n) => n.attributes['aria-label']).join('|');";
        Assert.Equal(string.Join('|', From(0, 11).Select(Name)), tab.Run(names));
        tab.Hash = Story(12);
        tab.Press(language == "de" ? "Runden 22–24 zeigen" : "Show rounds 22–24");
        Assert.Equal(string.Join('|', From(12, 24).Select(Name)), tab.Run(names));
        // The heading and the round are called what they were.
        Assert.Equal(string.Join('|', From(12, 24).Select(n => $"{heading}{n}")), tab.Run("return [...document.body.querySelectorAll('.turn-title')].map((n) => n.textContent).join('|');"));
        Assert.Equal(From(12, 24), Rounds(tab));
        Assert.Equal("true", tab.Run("return [...document.body.querySelectorAll('.copy-link')].every((n) => n.tag === 'button' && n.attributes.type === 'button' && n.attributes.title === n.attributes['aria-label']);"));

        // The playing page stays as it is.
        Assert.Equal("", Open(Feed, _table.Alice).Run(names));
    }

    [Fact]
    public void The_link_of_the_rounds_own_number_is_copied_and_nothing_else_changes()
    {
        Told(1, 24, (0, 11), (12, 24));
        var tab = Open(Story(12), before: Clipboard);
        tab.Run("scrollTo(0, 2300); pressable('Copy link to round 14')[0].focus();");
        tab.Heard();

        tab.Press("Copy link to round 14");

        Assert.Equal(Link(14), tab.Run("return copied;"));
        Assert.Contains("Round 14 Link copied Mira", tab.Page);
        Assert.Equal("Link copied", tab.Heard());
        Assert.Equal((Story(12), "2300"), (tab.Hash, ScrollY(tab)));
        Assert.Equal("Copy link to round 14", tab.Run("return document.activeElement.attributes['aria-label'];"));

        // Only the last one says so.
        tab.Press("Copy link to round 20");
        Assert.Equal(Link(20), tab.Run("return copied;"));
        Assert.Contains("Round 20 Link copied Mira", tab.Page);
        Assert.Equal(2, tab.Page.Split("Link copied").Length);
        Assert.Equal("Link copied", tab.Heard());
    }

    [Theory]
    [InlineData("en", "Copy link to round 14", "Link copied", "Link to round 14", "The browser did not copy it. Select the text and copy it yourself.")]
    [InlineData("de", "Link zu Runde 14 kopieren", "Link kopiert", "Link zu Runde 14", "Der Browser hat nicht kopiert. Markiere den Text und kopiere ihn selbst.")]
    public async Task Without_a_clipboard_it_is_copied_the_older_way_and_shown_if_that_fails_too(string language, string button, string done, string field, string failed)
    {
        await Speak(language);
        Told(1, 24, (0, 11), (12, 24));
        var tab = Open(Story(12), before: "document.execCommand = () => { globalThis.copied = `selected ${document.selected.value}`; return true; };");
        tab.Run($"scrollTo(0, 2300); pressable('{button}')[0].focus();");
        tab.Heard();

        tab.Press(button);
        Assert.Equal($"selected {Link(14)}", tab.Run("return copied;"));
        Assert.Equal(done, tab.Heard());
        Assert.Equal(button, tab.Run("return document.activeElement.attributes['aria-label'];"));

        const string fields = "return [...document.getElementById('app').querySelectorAll('input')].map((n) => `${n.attributes['aria-label']}: ${n.value}`).join('|');";
        Assert.Equal("", tab.Run(fields));
        tab.Run("document.execCommand = () => false; document.selected = null;");
        tab.Press(button);

        Assert.Equal($"{field}: {Link(14)}", tab.Run(fields));
        Assert.Equal($"{field} true", tab.Run("return `${document.activeElement.attributes['aria-label']} ${document.selected === document.activeElement}`;"));
        Assert.Contains(failed, tab.Page);
        Assert.Equal(failed, tab.Heard());
        Assert.Equal((Story(12), "2300"), (tab.Hash, ScrollY(tab)));

        // Once it works the link is no longer needed.
        tab.Run("document.execCommand = () => true;");
        tab.Press(button);
        Assert.Equal("", tab.Run(fields));
        Assert.DoesNotContain(failed, tab.Page);
    }

    [Fact]
    public void A_link_shown_further_up_goes_without_moving_the_round_whose_link_is_copied()
    {
        Told(1, 24, (0, 11), (12, 24));
        // A link shown for copying by hand takes 90 px from its round on.
        var tab = Open(Story(12), before: """
            const boxOf = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function () {
              const turn = shownRounds().find((n) => n.contains(this));
              if (!turn) return boxOf.call(this);
              const shownAt = shownRounds().findIndex((n) => n.querySelector('input'));
              const { top, bottom, height } = boxOf.call(turn);
              const below = shownAt >= 0 && shownRounds().indexOf(turn) > shownAt ? 90 : 0;
              return { top: top + below, bottom: bottom + below, height };
            };
            """);
        tab.Press("Copy link to round 14");
        Assert.Equal("1", tab.Run("return document.getElementById('app').querySelectorAll('input').length;"));
        tab.Run("scrollTo(0, 7590); document.execCommand = () => true;");

        tab.Press("Copy link to round 19");

        Assert.Equal("0", tab.Run("return document.getElementById('app').querySelectorAll('input').length;"));
        Assert.Equal("7500", ScrollY(tab));
    }

    [Fact]
    public void A_copy_that_ends_after_the_page_was_left_is_not_announced()
    {
        Told(1, 5);
        var tab = Open(Story(0), before: "navigator.clipboard = { writeText: () => new Promise((resolve) => { globalThis.copied = resolve; }) };");
        tab.Press("Copy link to round 3");
        tab.Hash = "#/account";

        tab.Run("copied();");

        Assert.Equal("", tab.Heard());
    }

    /// <summary>The app may be open at /index.html: that is the link's address too.</summary>
    [Fact]
    public void The_link_has_the_path_the_app_is_open_at()
    {
        Told(1, 5);
        var tab = Open(Story(0), before: Clipboard + "location.pathname = '/index.html';");

        tab.Press("Copy link to round 3");

        Assert.Equal($"https://play.example/index.html{Story(3)}", tab.Run("return copied;"));
    }

    /// <summary>The message and the link stand below the heading, which may be the last line on the screen (of 800 px here).</summary>
    [Theory]
    [InlineData(760, 2385)]
    [InlineData(500, 2300)]
    public void A_link_shown_for_copying_by_hand_comes_into_view_and_moves_nothing_if_it_is_there(int top, int scrolled)
    {
        Told(1, 24, (0, 11), (12, 24));
        var tab = Open(Story(12), before: $$"""
            document.execCommand = () => false;
            const wholePage = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function () {
              if (!this.classes.has('copy-by-hand') || this.childNodes.length === 0) return wholePage.call(this);
              const at = 2300 + {{top}} - scrollY;
              return { top: at, bottom: at + 125, height: 125 };
            };
            Element.prototype.scrollIntoView = function ({ block } = {}) {
              const { top, bottom } = this.getBoundingClientRect();
              if (block !== 'nearest' || top < 0) scrollY += top;
              else if (bottom > innerHeight) scrollY += bottom - innerHeight;
            };
            """);
        tab.Run("scrollTo(0, 2300);");

        tab.Press("Copy link to round 14");

        Assert.Equal("Link to round 14", tab.Run("return document.activeElement.attributes['aria-label'];"));
        Assert.Equal($"{scrolled}", ScrollY(tab));
    }

    [Fact]
    public void That_the_browser_did_not_copy_is_not_said_once_there_is_no_link_to_copy_by_hand()
    {
        Told(1, 5);
        var tab = Open(Story(0), before: "document.execCommand = () => false; navigator.clipboard = { writeText: () => new Promise((resolve, reject) => { globalThis.refuse = reject; }) };");
        tab.Press("Copy link to round 3");
        // The page is drawn anew.
        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");

        tab.Run("refuse(new Error('NotAllowedError'));");

        Assert.Equal("", tab.Heard());
    }

    /// <summary>Chat apps like to add something to a link, or take what stands behind it for a part of it.</summary>
    [Theory]
    [InlineData(".")]
    [InlineData("/")]
    [InlineData(")")]
    [InlineData("?x=1")]
    [InlineData("/2.")]
    public void A_link_with_something_added_leads_to_the_round_and_the_address_is_clean(string added)
    {
        Told(1, 24, (0, 11), (12, 24));
        var tab = Open("#/account");
        tab.Hash = Story(14) + added;
        Assert.Equal((Story(14), "h3: Round 14", "2500"), (tab.Hash, tab.Focused, ScrollY(tab)));

        // It is the same page in the history, and has its place there.
        tab.Run("scrollTo(0, 4100);");
        tab.Press("Codex");
        tab.Run("history.back();");
        Assert.Equal((Story(14), "4100"), (tab.Hash, ScrollY(tab)));
        tab.Run("history.back();");
        Assert.Equal("#/account", tab.Hash);

        // Past the sign-in, too.
        var visitor = Open(Story(14) + added, _app.Browser());
        visitor.Type("username", "alice").Type("password", Api.Password).Press("Sign in");
        Assert.Equal((Story(14), "h3: Round 14", "2500"), (visitor.Hash, visitor.Focused, ScrollY(visitor)));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("")]
    public void An_address_without_a_round_is_the_start_page(string round)
    {
        Assert.Equal("Your adventures · GhostQuillDM", Open($"#/adventures/{_table.Id}/story/{round}").Run("return document.title;"));
    }

    [Fact]
    public async Task A_copied_link_leads_to_the_round_also_past_the_sign_in_and_tells_others_nothing()
    {
        Told(1, 24, (0, 11), (12, 24));
        var reader = Open(Story(12), before: Clipboard);
        var hash = reader.Press("Copy link to round 14").Run("return copied;").Split('/', 4)[3];

        var tab = Open(hash, _app.Browser());
        tab.Type("username", "alice").Type("password", Api.Password).Press("Sign in");
        Assert.Equal(("h3: Round 14", "2500", Story(14)), (tab.Focused, ScrollY(tab), tab.Hash));

        var (carol, _) = await _app.ActiveUser(_table.Admin, "carol");
        (await carol.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        var outside = Open(hash, carol).Page;
        Assert.Equal(outside, Open("#/adventures/9999/story/14", carol).Page);
        Assert.DoesNotContain(Adventure, outside);
    }

    // ---- Around it

    [Fact]
    public void What_was_typed_on_the_playing_page_is_there_again_after_reading()
    {
        var tab = Open(Feed);
        tab.Type("action", "Mira listens at the door.").Type("text", "Back in a minute");

        tab.Hash = Story(0);
        tab.Run("history.back();");

        Assert.Equal(("Mira listens at the door.", "Back in a minute"), (tab.Value("action"), tab.Value("text")));
    }

    [Theory]
    // Further down, and back at the top, which is not where the page opened.
    [InlineData(4200)]
    [InlineData(0)]
    public void Going_back_and_a_reload_lead_to_where_the_reader_was(int place)
    {
        Told(1, 24, (0, 11), (12, 24));
        var browser = new SimulatedBrowser(_table.Bob);
        var tab = Open(Story(15), browser);
        tab.Run($"scrollTo(0, {place});");
        tab.Press("Codex");
        tab.Run("scrollTo(0, 90); history.back();");
        Assert.Equal((Story(15), $"{place}"), (tab.Hash, ScrollY(tab)));

        tab.Run("fire('pagehide');");
        var state = tab.Run("return JSON.stringify(history.state);");
        using var reloaded = new BrowserTab(browser, tab.Hash, tab.SessionStorage, before: Layout + $"history.replaceState({state}, '');");
        Assert.Equal($"{place}", ScrollY(reloaded));
    }

    /// <summary>
    /// The page may start with another round when the reader is back: the open chapter has closed before the part its address names, or a rebuild has given the
    /// chapter more rounds at its start. Where the reader was is a round, not a number of pixels.
    /// </summary>
    [Theory]
    [InlineData(false, 25, 44)]
    [InlineData(true, 25, 44)]
    [InlineData(false, 20, 49)]
    [InlineData(true, 20, 49)]
    public void Going_back_and_a_reload_find_the_scene_also_when_the_chapters_start_has_changed(bool reload, int first, int last)
    {
        Told(1, 49, (0, 24));
        var browser = new SimulatedBrowser(_table.Bob);
        var tab = Open(Story(25), browser);
        tab.Press("Show rounds 35–44").Press("Show rounds 45–49");
        // 200 px into round 46.
        tab.Run($"scrollTo(0, {500 + (21 * 1000) + 200});");
        const string seen = "const n = shownRounds().find((r) => r.getBoundingClientRect().bottom > 0); return `${n.attributes['aria-label']} ${n.getBoundingClientRect().top}`;";
        Assert.Equal("Round 46 -200", tab.Run(seen));

        if (reload)
        {
            tab.Run("fire('pagehide');");
            var state = tab.Run("return JSON.stringify(history.state);");
            ToldStory.Close(_table, [(0, first - 1), (first, last)]);
            tab = new BrowserTab(browser, tab.Hash, tab.SessionStorage, before: Layout + $"history.replaceState({state}, '');");
            _tabs.Add(tab);
        }
        else
        {
            tab.Press("Codex");
            ToldStory.Close(_table, [(0, first - 1), (first, last)]);
            tab.Run("history.back();");
        }

        Assert.Equal(last == 44 ? From(45, 49) : From(20, 49), Rounds(tab));
        Assert.Equal("Round 46 -200", tab.Run(seen));
    }

    [Fact]
    public void Who_was_at_a_round_that_is_on_another_page_by_now_comes_back_to_the_round_of_the_address()
    {
        Told(1, 49, (0, 24));
        var tab = Open(Story(25));
        tab.Press("Show rounds 35–44").Press("Show rounds 45–49");
        tab.Run("scrollTo(0, 3000);");
        tab.Press("Codex");
        ToldStory.Close(_table, (0, 24), (25, 43));

        tab.Run("history.back();");

        Assert.Equal(From(44, 49), Rounds(tab));
        Assert.Equal(("h3: Round 45", "1500"), (tab.Focused, ScrollY(tab)));
    }

    /// <summary>The page that said the round is not there yet kept a place too, but not one in the story.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Who_opened_the_link_before_the_round_was_told_comes_back_to_the_round(bool reload)
    {
        Told(1, 27, (0, 24));
        var browser = new SimulatedBrowser(_table.Bob);
        var tab = Open(Story(28), browser);
        Assert.Equal("There is no round 28 yet", Heading(tab));
        if (reload)
        {
            tab.Run("fire('pagehide');");
            var state = tab.Run("return JSON.stringify(history.state);");
            Told(28, 28);
            tab = new BrowserTab(browser, tab.Hash, tab.SessionStorage, before: Layout + $"history.replaceState({state}, '');");
            _tabs.Add(tab);
        }
        else
        {
            tab.Press("Codex");
            Told(28, 28);
            tab.Run("history.back();");
        }

        Assert.Equal(("h3: Round 28", "3500"), (tab.Focused, ScrollY(tab)));
    }

    [Fact]
    public void Who_has_scrolled_past_the_last_round_comes_back_there()
    {
        Told(1, 27, (0, 24));
        var tab = Open(Story(26));
        tab.Run("scrollTo(0, 3600);");

        tab.Press("Codex");
        tab.Run("history.back();");

        Assert.Equal("3600", ScrollY(tab));
    }

    [Fact]
    public void Going_back_brings_the_parts_the_reader_had_loaded()
    {
        Told(1, 60, (0, 24));
        var tab = Open(Story(25));
        tab.Press("Show rounds 35–44").Press("Show rounds 45–54");
        tab.Run("scrollTo(0, 26100);");

        tab.Hash = "#/account";
        tab.Run("history.back();");

        Assert.Equal(From(25, 54), Rounds(tab));
        Assert.Equal("26100", ScrollY(tab));
    }

    [Fact]
    public void A_change_of_the_language_keeps_the_page_and_the_place()
    {
        Told(1, 60, (0, 24));
        var tab = Open(Story(25));
        tab.Press("Show rounds 35–44").Run("scrollTo(0, 12300);");

        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");

        Assert.Equal(("Kapitel 2, Runden 25–60", "12300"), (Heading(tab), ScrollY(tab)));
        Assert.Equal(From(25, 44), Rounds(tab));
    }

    [Fact]
    public void The_menu_marks_the_adventures()
    {
        var tab = Open(Story(0));

        Assert.Equal("Adventures: true", tab.Run("return [...document.getElementById('nav').querySelectorAll('[aria-current]')].map((a) => `${a.textContent}: ${a.attributes['aria-current']}`).join(', ');"));
    }

    [Fact]
    public void Opening_a_chapter_costs_the_same_with_three_hundred_rounds_as_with_thirty()
    {
        const string measure = "return [requests.filter((r) => r.includes('/adventures/')).join(), all(document.getElementById('app'), () => true).length].join(' ; ');";
        Told(1, 32, (0, 9), (10, 19), (20, 29));
        var (closed, open) = (Open(Story(10)).Run(measure), Open(Story(30)).Run(measure));
        Assert.Contains($"GET /api/adventures/{_table.Id},GET /api/adventures/{_table.Id}/story?chapterOf=10 ;", closed);

        Told(33, 302);
        ToldStory.Close(_table, [.. Enumerable.Range(0, 30).Select(i => (i * 10, (i * 10) + 9))]);

        Assert.Equal(closed, Open(Story(10)).Run(measure));
        Assert.Equal(open.Replace("chapterOf=30", "chapterOf=300", StringComparison.Ordinal), Open(Story(300)).Run(measure));
    }

    [Fact]
    public void What_only_the_stylesheet_does()
    {
        NarrowStyles.AssertHasEverywhere(".reading { width: 100%; max-width: 44rem; margin-inline: auto; overflow-wrap: anywhere; }");
        NarrowStyles.AssertHasEverywhere(".chapter-nav { display: flex; flex-wrap: wrap;");
        NarrowStyles.AssertHasEverywhere(".reading .turn-head { flex-wrap: nowrap;");
        NarrowStyles.AssertHas(".copy-link", "width: 2.75rem; height: 2.75rem");
        NarrowStyles.AssertHasEverywhere(".copy-link:focus-visible { outline: 2px solid var(--accent);");
        // An action's text keeps the same distance to both edges of its box.
        NarrowStyles.AssertHasEverywhere(".action { border-left: 3px solid var(--accent); padding: 0.3rem 0.7rem;");
        NarrowStyles.AssertHas(".so-far .btn, .chapter-nav .btn, .reading .page-head .btn, .reading-more .btn", "min-height: 2.75rem");
    }
}
