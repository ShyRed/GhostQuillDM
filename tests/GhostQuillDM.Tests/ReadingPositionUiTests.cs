using System.Globalization;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// The reading position on the pages (#146, spec §8): the playing page opens at the first unread round, and reading moves the position along. The real
/// web UI in a <see cref="BrowserTab"/> against the real server, with long stories written straight into the feed (<see cref="ToldStory"/>). What the
/// server does with it is in <see cref="ReadingPositionTests"/>.
/// </summary>
public sealed class ReadingPositionUiTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, FakeLlmServer.Reply("The tide turns."));
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        }
        await _table.StartOk();
        await _table.WaitForPhaseAsync(1, "players");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Feed => $"#/adventures/{_table.Id}/feed";
    private string Story(int round) => $"#/adventures/{_table.Id}/story/{round}";

    private void Told(int from, int to, params (int First, int Last)[] chapters) => ToldStory.Write(_table, from, to, chapters);

    /// <summary>
    /// A stand-in for the layout: the header is 100 px high, the first round stands 500 px down the page, each is 1,000 px high (or what <c>heights</c>
    /// says) and ends with its DM turn, and the bar at the lower edge of the screen of 800 px takes 60.
    /// </summary>
    private const string Layout = """
        globalThis.heights = {};
        const shownRounds = () => [...document.body.querySelectorAll('.turn')];
        const numberOf = (n) => Number(n.attributes['aria-label'].replace(/^(Round|Runde) /, '').replace(/^(Opening|Eröffnung)$/, '0'));
        const plainBox = Element.prototype.getBoundingClientRect;
        const boxAt = (top, height) => ({ top: top - scrollY, bottom: top - scrollY + height, height });
        Element.prototype.getBoundingClientRect = function () {
          if (this.classes.has('topbar')) return { top: 0, bottom: 100, height: 100 };
          if (this.classes.has('turn-bar')) return { top: 740, bottom: 800, height: this.hidden ? 0 : 60 };
          let round = this;
          while (round && !round.classes?.has('turn')) round = round.parentNode;
          if (!round || !round.isConnected) return plainBox.call(this);
          let top = 500;
          for (const n of shownRounds()) { if (n === round) break; top += heights[numberOf(n)] ?? 1000; }
          return boxAt(top, heights[numberOf(round)] ?? 1000);
        };
        Element.prototype.scrollIntoView = function () { scrollY += this.getBoundingClientRect().top - 100; };
        // The user scrolls until the lower edge of the screen is `px` below the end of the round: by itself, so far that the bar does not cover it.
        globalThis.readTo = (round, px = 60) => {
          const at = shownRounds().find((n) => numberOf(n) === round);
          scrollY += at.getBoundingClientRect().bottom - innerHeight + px;
          fire('scroll');
        };
        """;

    private BrowserTab Open(string hash, HttpClient? who = null, string before = "") => Open(hash, new SimulatedBrowser(who ?? _table.Bob), before);

    private BrowserTab Open(string hash, SimulatedBrowser browser, string before = "")
    {
        var tab = new BrowserTab(browser, hash, before: Layout + before);
        _tabs.Add(tab);
        tab.Heard();
        return tab;
    }

    private async Task HasRead(int round, int attempt = 1, HttpClient? who = null) =>
        (await (who ?? _table.Bob).PutAsJsonAsync($"/api/adventures/{_table.Id}/read", new { round, attempt })).EnsureSuccessStatusCode();

    /// <summary>The round the server has for the user, or null.</summary>
    private async Task<int?> Position(HttpClient? who = null) => (await PositionAndVersion(who))?.Round;

    private async Task<ReadRow?> PositionAndVersion(HttpClient? who = null) =>
        (await (who ?? _table.Bob).GetFromJsonAsync<ReadSliceRow>($"/api/adventures/{_table.Id}/story?last=1"))!.Read;

    private static List<int> Rounds(BrowserTab tab) => [.. tab.Run("return shownRounds().map(numberOf).join(' ');").Split(' ').Select(n => int.Parse(n, CultureInfo.InvariantCulture))];

    private static IEnumerable<int> From(int first, int last) => Enumerable.Range(first, last - first + 1);

    private static string ScrollY(BrowserTab tab) => tab.Run("return scrollY;");

    /// <summary>How often the page has told the server how far the user is.</summary>
    private static string Sent(BrowserTab tab) => tab.Run("return requests.filter((r) => r.startsWith('PUT') && r.endsWith('/read')).length;");

    /// <summary>What a screen reader reads with the heading that has the focus.</summary>
    private static string Described(BrowserTab tab) => tab.Run("""
        return (document.activeElement.attributes['aria-describedby'] ?? '').split(' ').filter(Boolean)
          .map((id) => all(document.body, (n) => n.id === id && shown(n))[0].textContent).join(' + ');
        """);

    private const string Line = "New since your last visit";
    private const string Changed = "Changed since you read it";

    // ---- Where the playing page opens

    [Theory]
    [InlineData(28, 28, 1)]
    [InlineData(25, 26, 0)]
    [InlineData(20, 21, 0)]
    public async Task With_unread_rounds_it_opens_at_the_first_of_them_below_a_line_that_says_so(int read, int first, int place)
    {
        Told(1, 30, (0, 11));
        await HasRead(read);

        var tab = Open(Feed);

        Assert.Equal(From(first, 30), Rounds(tab));
        // 8 px below the header.
        Assert.Equal($"{500 + (1000 * place) - 108}", ScrollY(tab));
        Assert.Equal(($"h3: Round {read + 1}", Line), (tab.Focused, Described(tab)));
        Assert.Contains($"{Line} Round {read + 1} ", tab.Page);
        Assert.Equal(2, tab.Page.Split(Line).Length);
        Assert.DoesNotContain("Read on from", tab.Page);
        // Nothing of what was loaded is announced; the bar points to the newest round as ever, unless the page opens at it.
        Assert.Equal("", tab.Heard());
        Assert.Equal(read < 29, tab.Offers("Read it ↓"));
    }

    [Fact]
    public async Task With_more_than_ten_it_opens_at_the_first_of_the_newest_ten_and_offers_to_read_on()
    {
        Told(1, 30, (0, 11));
        await HasRead(5);

        var tab = Open(Feed);

        Assert.Equal(From(21, 30), Rounds(tab));
        Assert.Equal(("h3: Round 21", "392"), (tab.Focused, ScrollY(tab)));
        Assert.Contains($"{Line} Read on from round 6 Round 21 ", tab.Page);
        // Only what has been on the screen to its end counts, and the way to the rounds before is no such thing.
        Assert.Equal(5, await Position());
        tab.Press("Read on from round 6");
        Assert.Equal((Story(6), "h3: Round 6"), (tab.Hash, tab.Focused));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public async Task With_nothing_unread_or_nothing_known_it_opens_at_the_newest_round_without_a_line(int? read)
    {
        Told(1, 30, (0, 11));
        if (read is { } round)
        {
            await HasRead(round);
        }

        var tab = Open(Feed);

        Assert.Equal(From(28, 30), Rounds(tab));
        Assert.Equal(("h3: Round 30", "2392", ""), (tab.Focused, ScrollY(tab), Described(tab)));
        Assert.DoesNotContain(Line, tab.Page);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_round_that_is_being_written_or_has_failed_is_not_unread_text(bool failed)
    {
        Told(1, 10);
        ToldStory.Start(_table, 11, failed);
        await HasRead(10);
        var tab = Open(Feed);
        Assert.Equal("h3: Round 11", tab.Focused);
        Assert.DoesNotContain(Line, tab.Page);
        tab.Run("readTo(11);");
        Assert.Equal(("0", 10), (Sent(tab), await Position()));

        // The one before it is.
        await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/read", new { round = 9, attempt = 1 });
        Assert.Contains($"{Line} Round 10 ", Open(Feed, _table.Alice).Page);
    }

    [Fact]
    public async Task Coming_back_to_it_opens_it_at_what_is_unread_again()
    {
        Told(1, 30);
        await HasRead(25);
        var tab = Open(Feed);
        tab.Run("readTo(27);");
        tab.Hash = "#/account";

        tab.Run("history.back();");
        tab.Heard();

        Assert.Equal("h3: Round 28", tab.Focused);
        Assert.Contains($"{Line} Round 28 ", tab.Page);
    }

    [Fact]
    public async Task The_line_stays_while_the_page_is_open_and_goes_with_the_next_visit()
    {
        Told(1, 30);
        await HasRead(28);
        var tab = Open(Feed);

        tab.Run("readTo(29); readTo(30);");
        tab.PassSecond();
        tab.Receive([("dm_turn_started", """{"roundId":1031,"round":31,"actions":[],"at":"2026-12-01T00:00:00Z"}""", 100_001)]);
        tab.Press("Show rounds 23–27");

        Assert.Equal(From(23, 31), Rounds(tab));
        Assert.Contains($"{Line} Round 29 ", tab.Page);
        Assert.Equal(30, await Position());
        Assert.DoesNotContain(Line, Open(Feed).Page);
    }

    [Fact]
    public async Task An_unsent_action_and_the_focus_stay_where_the_user_has_them()
    {
        Told(1, 30);
        await HasRead(28);
        var browser = new SimulatedBrowser(_table.Bob);
        var tab = Open(Feed, browser);
        tab.Type("action", "Mira lights the lamp.");

        using var again = new BrowserTab(browser, Feed, tab.SessionStorage, before: Layout);
        again.Run("named('action').focus();");
        again.Heard();

        Assert.Equal("Mira lights the lamp.", again.Value("action"));
        Assert.StartsWith("textarea", again.Focused, StringComparison.Ordinal);
        Assert.Contains($"{Line} Round 29 ", again.Page);
    }

    [Fact]
    public async Task After_the_servers_database_was_restored_it_opens_by_what_that_one_knows()
    {
        Told(1, 30);
        await HasRead(28);
        var tab = Open(Feed);
        tab.Run("readTo(30);");
        _app.Execute("UPDATE reading_positions SET round = 26", 0);

        tab.Run("streams.at(-1).handlers.reset();");
        tab.Heard();

        Assert.Equal(From(27, 30), Rounds(tab));
        Assert.Equal("h3: Round 27", tab.Focused);
        Assert.Contains($"{Line} Round 27 ", tab.Page);
        tab.Run("passSecond(); readTo(27);");
        Assert.Equal(27, await Position());
    }

    [Fact]
    public async Task Opening_the_page_costs_the_same_with_three_hundred_rounds_as_with_thirty()
    {
        const string measure = "return [requests.filter((r) => r.includes('/adventures/')).join(), shownRounds().length, all(document.body.querySelector('.story'), () => true).length].join(' ; ');";
        Told(1, 30);
        foreach (var (who, behind) in new[] { (_table.Alice, 6), (_table.Bob, 25) })
        {
            await HasRead(30 - behind, who: who);
        }
        var (few, many) = (Open(Feed, _table.Alice).Run(measure), Open(Feed).Run(measure).Replace("round 6", "round N", StringComparison.Ordinal));
        Told(31, 300);
        await HasRead(294, who: _table.Alice);
        await HasRead(275);

        Assert.Equal(few, Open(Feed, _table.Alice).Run(measure));
        Assert.Equal(many, Open(Feed).Run(measure));
    }

    // ---- What counts as read

    [Theory]
    // Its last line has to be there, also with the bar for a newer round over the lower edge of the screen, or the header over the upper one.
    [InlineData("readTo(29, -5);", 28)]
    [InlineData("readTo(29, 0);", 29)]
    [InlineData("readTo(29, 680);", 29)]
    [InlineData("readTo(29, 685);", 28)]
    [InlineData("heights[29] = 3000; readTo(29, -10);", 28)]
    [InlineData("heights[29] = 3000; readTo(29, 0);", 29)]
    [InlineData("scrollY = 0; fire('scroll'); readTo(29, 40); ", 29)]
    // The end went across the screen with a step of less than a screen: a page down.
    [InlineData("readTo(29, -10); readTo(29, 740);", 29)]
    [InlineData("readTo(29, -10); readTo(29, 900);", 28)]
    public async Task A_round_is_read_once_the_end_of_its_dm_turn_is_on_the_screen(string scrolled, int position)
    {
        Told(1, 30);
        await HasRead(28);
        // No bar: that is the next test's.
        var tab = Open(Feed, before: "const real = Element.prototype.getBoundingClientRect; Element.prototype.getBoundingClientRect = function () { return this.classes.has('turn-bar') ? { top: 800, bottom: 800, height: 0 } : real.call(this); };");

        tab.Run(scrolled);

        Assert.Equal(position, await Position());
    }

    [Fact]
    public async Task What_the_bar_or_a_keyboard_covers_is_not_on_the_screen()
    {
        Told(1, 30);
        await HasRead(28);
        var tab = Open(Feed);
        Assert.True(tab.Offers("Read it ↓"));
        tab.Run("readTo(29, 50);");
        Assert.Equal(28, await Position());
        // Zoomed in with two fingers, or with a keyboard, less of the page can be seen than the window has.
        tab.Run("globalThis.visualViewport = { offsetTop: 0, height: 500 }; readTo(29, 200);");
        Assert.Equal(28, await Position());

        tab.Run("readTo(29, 310);");

        Assert.Equal(29, await Position());
    }

    [Fact]
    public async Task A_short_turn_that_is_on_the_screen_when_the_page_opens_is_read_at_once_but_not_before_it_is_in_its_place()
    {
        Told(1, 30);
        await HasRead(26);
        // Before the page is where it opens, its top is on the screen, and the end of round 27 with it.
        var tab = new BrowserTab(new SimulatedBrowser(_table.Bob), Feed, before: Layout + "heights = { 27: 200, 28: 200, 29: 200 };");
        _tabs.Add(tab);
        tab.Run("fire('scroll');");
        Assert.Equal("0", Sent(tab));

        tab.Heard();

        Assert.Equal(("1", 29), (Sent(tab), await Position()));
        Assert.Contains($"{Line} Round 27 ", tab.Page);
    }

    [Fact]
    public async Task In_a_tab_nobody_sees_nothing_is_read_until_it_comes_to_the_front()
    {
        Told(1, 30);
        await HasRead(28);
        var tab = Open(Feed);
        tab.Show(false);
        tab.Run("readTo(29);");
        Assert.Equal(28, await Position());

        tab.Show(true);

        Assert.Equal(29, await Position());
    }

    [Fact]
    public async Task A_turn_that_is_being_written_counts_once_it_is_finished()
    {
        Told(1, 10);
        await HasRead(10);
        var tab = Open(Feed);
        ToldStory.Start(_table, 11);
        tab.Receive([("dm_turn_started", """{"roundId":1011,"round":11,"actions":[],"at":"2026-12-01T00:00:00Z"}""", 100_001)]);
        tab.Run("""streams.at(-1).handlers.dm_turn_delta({ data: '{"roundId":1011,"round":11,"attempt":1,"text":"The door"}', lastEventId: '' }); readTo(11);""");
        Assert.Equal("0", Sent(tab));

        ToldStory.Rewrite(_table, 11, 1);
        tab.Receive([("dm_turn", ToldStory.Rewritten(11, 1), 100_002)]);

        Assert.Equal(11, await Position());
    }

    [Fact]
    public async Task Somebody_the_server_knows_nothing_about_gets_a_position_by_reading_on_the_playing_page()
    {
        Told(1, 30);
        var tab = Open(Feed);
        Assert.Null(await Position());

        tab.Run("readTo(30);");

        Assert.Equal(30, await Position());
    }

    // ---- A turn written again

    [Fact]
    public async Task A_turn_that_was_written_again_since_says_so_until_it_was_seen()
    {
        Told(1, 30);
        await HasRead(30);
        ToldStory.Rewrite(_table, 30, 2);

        var tab = Open(Feed);

        Assert.Contains($"{Line} Round 30 {Changed} ", tab.Page);
        Assert.Equal(("h3: Round 30", $"{Line} + {Changed}"), (tab.Focused, Described(tab)));
        tab.Run("readTo(30);");
        Assert.Equal(new ReadRow(30, 2), await PositionAndVersion());
        // Not taken away under the reader's eyes, but once they are elsewhere.
        Assert.Contains(Changed, tab.Page);
        tab.Run("scrollTo(0, 0); fire('scroll');");
        Assert.DoesNotContain(Changed, tab.Page);
        Assert.DoesNotContain(Line, Open(Feed).Page);
    }

    [Theory]
    // The reader is further up, or in another tab; or they see how it changes.
    [InlineData("scrollTo(0, 0); fire('scroll');", true)]
    [InlineData("show(false);", true)]
    [InlineData("", false)]
    public async Task One_that_changes_while_the_page_is_open_says_so_unless_the_reader_sees_it(string where, bool says)
    {
        Told(1, 30);
        var tab = Open(Feed);
        tab.Run($"readTo(30); {where}");
        tab.PassSecond();

        ToldStory.Rewrite(_table, 30, 2);
        tab.Receive([("dm_turn", ToldStory.Rewritten(30, 2), 100_001)]);

        Assert.Equal(says, tab.Page.Contains(Changed, StringComparison.Ordinal));
        Assert.Equal(says ? 1 : 2, (await PositionAndVersion())!.Attempt);
        Assert.Contains("The DM tells round 30 again.", tab.Page);
    }

    [Fact]
    public async Task What_somebody_never_read_has_not_changed_for_them()
    {
        Told(1, 30);
        await HasRead(29);
        ToldStory.Rewrite(_table, 30, 2);

        var tab = Open(Feed);

        Assert.Contains($"{Line} Round 30 ", tab.Page);
        Assert.DoesNotContain(Changed, tab.Page);
    }

    [Fact]
    public async Task The_host_has_read_what_they_wrote_themselves()
    {
        var tab = Open(Feed, _table.Alice, before: "heights = { 0: 100 };");
        Assert.Equal(new ReadRow(0, 1), await PositionAndVersion(_table.Alice));
        tab.PassSecond();
        // The new text is too long for the screen.
        tab.Press("Edit").Type("turn-edit-0", "The tide turns, and turns again.").Run("heights = { 0: 3000 };");

        tab.Press("Save turn");
        tab.Receive([("dm_turn", _app.Text("SELECT data FROM feed_events WHERE type = 'dm_turn' ORDER BY id DESC LIMIT 1")!, 100_001)]);

        Assert.Contains("and turns again.", tab.Page);
        Assert.DoesNotContain(Changed, tab.Page);
        Assert.Equal(new ReadRow(0, 2), await PositionAndVersion(_table.Alice));
    }

    // ---- The reading pages

    [Fact]
    public async Task Reading_on_from_chapter_to_chapter_moves_the_position_along()
    {
        Told(1, 48, (0, 11), (12, 24));
        await HasRead(5);
        var tab = Open(Feed);
        tab.Press("Read on from round 6");
        tab.Heard();

        tab.Run("for (let round = 6; round <= 11; round++) readTo(round);");
        tab.PassSecond();
        Assert.Equal(11, await Position());
        tab.Press("Next chapter");
        tab.Heard();
        tab.Run("for (let round = 12; round <= 24; round++) readTo(round);");
        tab.Press("Next chapter");
        tab.Heard();
        tab.Run("for (let round = 25; round <= 34; round++) readTo(round);");
        tab.Press("Show rounds 35–44");
        tab.Run("readTo(35);");
        tab.PassSecond();

        Assert.Equal(35, await Position());
        // On another device it goes on from there.
        var phone = Open(Feed);
        Assert.Contains($"{Line} Read on from round 36 Round 39 ", phone.Page);
    }

    [Theory]
    // An old chapter, and a later scene somebody has sent the link to.
    [InlineData(3)]
    [InlineData(20)]
    public async Task Looking_something_up_changes_nothing(int round)
    {
        Told(1, 48, (0, 11), (12, 24));
        await HasRead(13);
        var tab = Open(Story(round));

        tab.Run("for (const n of shownRounds().map(numberOf)) if (n !== 14) readTo(n);".Replace("n !== 14", round == 20 ? "n > 14" : "true", StringComparison.Ordinal));

        Assert.Equal(("0", 13), (Sent(tab), await Position()));
        Assert.DoesNotContain(Line, tab.Page);
    }

    [Fact]
    public async Task Without_a_position_there_is_nothing_to_read_on_from()
    {
        Told(1, 30, (0, 11));
        var tab = Open(Story(0));

        tab.Run("for (let round = 0; round <= 11; round++) readTo(round);");

        Assert.Equal("0", Sent(tab));
        Assert.Null(await Position());
    }

    [Fact]
    public async Task Somebody_who_read_on_elsewhere_meanwhile_stays_there()
    {
        Told(1, 30, (0, 11));
        await HasRead(5);
        var tab = Open(Story(6));
        await HasRead(20);

        tab.Run("readTo(6);");
        tab.PassSecond();
        tab.Run("readTo(7);");
        tab.PassSecond();

        Assert.Equal(20, await Position());
        Assert.Equal("1", Sent(tab));
    }

    // ---- Sending it

    [Fact]
    public async Task It_is_sent_when_it_changes_and_not_with_every_movement()
    {
        Told(1, 30);
        await HasRead(20);
        var tab = Open(Feed);

        tab.Run("readTo(21); readTo(21, 10); readTo(21, 20); readTo(21, 30);");
        Assert.Equal("1", Sent(tab));

        // In a hurry: what comes within the next second goes in one.
        tab.Run("readTo(22); readTo(23); readTo(24); readTo(25);");
        Assert.Equal(("1", 21), (Sent(tab), await Position()));
        tab.PassSecond();
        Assert.Equal(("2", 25), (Sent(tab), await Position()));
        tab.PassSecond().PassSecond();
        Assert.Equal("2", Sent(tab));
    }

    [Theory]
    [InlineData("fire('pagehide');")]
    [InlineData("show(false);")]
    [InlineData("location.hash = '#/account';")]
    [InlineData("press('Sign out');")]
    public async Task What_was_read_last_gets_there_when_the_page_is_left(string leaves)
    {
        Told(1, 30, (0, 11));
        await HasRead(20);
        // Requests that go on when the page is closed.
        var tab = Open(Feed, new SimulatedBrowser(await Device("bob")), before: "const real = fetch; globalThis.fetch = (url, init) => { if (url.endsWith('/read') && !init.keepalive) throw new Error('lost'); return real(url, init); };");
        tab.Run("readTo(21); readTo(22);");
        Assert.Equal(21, await Position());

        tab.Run(leaves);

        Assert.Equal((22, "2"), (await Position(), Sent(tab)));
    }

    [Fact]
    public async Task Nothing_is_sent_for_a_user_who_is_gone()
    {
        Told(1, 30);
        await HasRead(20);
        await HasRead(20, who: _table.Alice);
        var browser = new SimulatedBrowser(await Device("bob"));
        var tab = Open(Feed, browser);
        var other = Open("#/", browser);
        tab.Run("readTo(21); readTo(22);");

        // Bob signs out in another tab of the browser, and Alice signs in.
        other.Press("Sign out");
        (await browser.Client.Login("alice")).EnsureSuccessStatusCode();
        other.TellOtherTabs();
        tab.PassSecond();

        Assert.Equal((21, 20), (await Position(), await Position(_table.Alice)));
    }

    private async Task<HttpClient> Device(string username)
    {
        var device = _app.Browser();
        (await device.Login(username)).EnsureSuccessStatusCode();
        return device;
    }

    [Fact]
    public async Task A_page_opened_before_the_last_position_is_stored_goes_by_it_all_the_same()
    {
        Told(1, 30, (0, 24));
        await HasRead(26);
        var tab = Open(Story(25));
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/read'; readTo(27); readTo(28);");
        Assert.Equal(26, await Position());

        // The page does not wait for it.
        tab.Hash = Feed;
        tab.Heard();

        Assert.Equal("h3: Round 29", tab.Focused);
        Assert.Contains($"{Line} Round 29 ", tab.Page);
        tab.Run("release();");
        Assert.Equal(28, await Position());
    }

    [Fact]
    public async Task That_it_could_not_be_stored_is_never_shown_and_it_gets_there_later()
    {
        Told(1, 30);
        await HasRead(20);
        var tab = Open(Feed);
        var page = tab.Page;
        tab.Run("offline = true; readTo(21); fire('scroll');");
        tab.PassSecond().PassSecond();
        Assert.Equal((page, "", "1"), (tab.Page, tab.Heard(), Sent(tab)));

        tab.Run("offline = false; readTo(22);");
        Assert.Equal(22, await Position());

        // The last of all is tried once more when the page is left.
        tab.PassSecond();
        tab.Run("offline = true; readTo(23);");
        tab.Run("offline = false; location.hash = '#/account';");
        Assert.Equal(23, await Position());
    }

    [Fact]
    public async Task Who_is_kicked_while_the_page_is_open_leaves_nothing_behind()
    {
        Told(1, 30);
        await HasRead(20);
        var tab = Open(Feed);
        (await _table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{_table.BobMe.Id}/kick", new { npc = false, block = false })).EnsureSuccessStatusCode();

        tab.Run("readTo(21);");
        tab.PassSecond();
        tab.Hash = "#/account";

        Assert.Equal(0, _app.Count("reading_positions"));
        Assert.DoesNotContain("Something went wrong", tab.Page);
    }

    [Fact]
    public async Task In_german_it_reads_as_german()
    {
        (await _table.Bob.PutAsJsonAsync("/api/auth/me/language", new { language = "de" })).EnsureSuccessStatusCode();
        Told(1, 30, (0, 11));
        await HasRead(5);
        Assert.Contains("Neu seit deinem letzten Besuch Ab Runde 6 weiterlesen Runde 21 ", Open(Feed, before: "Object.freeze(heights);").Page);
        await HasRead(30);
        ToldStory.Rewrite(_table, 30, 2);

        Assert.Contains("Neu seit deinem letzten Besuch Runde 30 Geändert, seit du es gelesen hast", Open(Feed).Page);
    }
}
