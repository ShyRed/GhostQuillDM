using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// What a user types on the playing page and has not sent (#101, spec §8 "Unsaved changes"): the action, the shorter version of a long one, an OOC
/// message, and the host's edit of a DM turn. The real web UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class UnsentStoryTextTests : IAsyncLifetime
{
    private const string Action = "action-text";
    private const string Shorter = "condensed-text";
    private const string Ooc = "text";
    private const string Turn = "turn";
    private const string Unsent = "This text has not been sent yet.";
    private const string Back = "Your unsent text is back.";
    private const string Discard = "Discard changes";
    private const string Continue = "Continue editing";
    private const string Submit = "Submit action";
    private const string SaveTurn = "Save turn";
    private const string SaveShorter = "Save shorter version";
    private const string Copy = "Copy text";
    private const string DiscardText = "Discard text";
    private const string Sure = "Really discard?";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private readonly Dictionary<HttpClient, SimulatedBrowser> _browsers = [];
    private Table _table = null!;
    /// <summary>While it is not done, the DM is writing.</summary>
    private Task _writing = Task.CompletedTask;
    /// <summary>While it is not done, a shorter version is being made.</summary>
    private Task _condensing = Task.CompletedTask;
    /// <summary>The test has ended, perhaps before it let the DM go on.</summary>
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, Route(Table.IsCondensing, async context =>
        {
            await Task.WhenAny(_condensing, _over.Task);
            await Reply("MADE-SHORTER")(context);
        }, async context =>
        {
            await Task.WhenAny(_writing, _over.Task);
            await Reply("The tide turns.")(context);
        }), utilityModel: "fake-utility");
        await _table.HostPlaysAsync();
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        }
        await _table.StartOk();
        await _table.WaitForPhaseAsync(1, "players");
    }

    public async Task DisposeAsync()
    {
        _over.TrySetResult();
        _tabs.ForEach(t => t.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Feed => $"#/adventures/{_table.Id}/feed";
    private string ActionUrl => $"PUT /api/adventures/{_table.Id}/action";
    private string OocUrl => $"POST /api/adventures/{_table.Id}/ooc";

    /// <summary>Opens the playing page in a tab of the user's one browser; <paramref name="sessionStorage"/> is what a reloaded or duplicated tab has.</summary>
    private BrowserTab Open(HttpClient who, Dictionary<string, string>? sessionStorage = null)
    {
        if (!_browsers.TryGetValue(who, out var browser))
        {
            _browsers[who] = browser = new SimulatedBrowser(who);
        }
        var tab = new BrowserTab(browser, Feed, sessionStorage is null ? null : new(sessionStorage));
        _tabs.Add(tab);
        return tab;
    }

    private BrowserTab Rebuild(BrowserTab tab, string how)
    {
        switch (how)
        {
            case "another page":
                tab.Hash = "#/account";
                tab.Hash = Feed;
                return tab;
            case "language":
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'en'; lang.dispatch('change');");
                return tab;
            default:
                _tabs.Remove(tab);
                tab = tab.Reload();
                _tabs.Add(tab);
                return tab;
        }
    }

    /// <summary>The stream brings the tab everything the feed has.</summary>
    private BrowserTab Hear(BrowserTab tab)
    {
        var events = new List<(string, string, long)>();
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, data, id FROM feed_events WHERE adventure_id = $id ORDER BY id";
        command.Parameters.AddWithValue("$id", _table.Id);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                events.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }
        tab.Receive(events);
        return tab;
    }

    /// <summary>The round moves on without the ones who have not acted, as at a deadline.</summary>
    private async Task MoveOnAsync(int from)
    {
        (await _table.ForceTurn(round: from)).EnsureSuccessStatusCode();
        await _table.WaitForPhaseAsync(from + 1, "players");
    }

    private static int Requests(BrowserTab tab, string request) =>
        int.Parse(tab.Run($"return requests.filter((r) => r === '{request}').length;"), System.Globalization.CultureInfo.InvariantCulture);

    private static bool Shows(BrowserTab tab, string name) =>
        tab.Run($"const n = document.getElementById('app').querySelector('[name=\"{name}\"]') ?? document.getElementById('app').querySelector('[id=\"{name}\"]'); return Boolean(n && shown(n));") == "true";

    private List<string> Messages() => [.. (_app.Text("SELECT COALESCE(GROUP_CONCAT(data, ' | '), '') FROM feed_events WHERE adventure_id = $id AND type = 'ooc'", _table.Id) ?? "")
        .Split(" | ", StringSplitOptions.RemoveEmptyEntries).Select(d => System.Text.Json.JsonDocument.Parse(d).RootElement.GetProperty("text").GetString()!)];

    /// <summary>The text of a kept form that can no longer be sent.</summary>
    private static string Kept(BrowserTab tab) =>
        tab.Run("return [...document.getElementById('app').querySelectorAll('.kept-text')].map((n) => n.querySelector('textarea').value).join(' | ');");

    private static string LongAction(string start) => start + new string('x', 16_000);

    /// <summary>The user's page with <paramref name="text"/> typed into one of the four forms.</summary>
    private async Task<BrowserTab> TypedAsync(string form, string text)
    {
        if (form == Shorter)
        {
            await _table.ActOk(_table.Bob, 1, LongAction("I sail."));
            await _table.WaitForCondensedAsync(_table.Bob);
        }
        var tab = Open(form == Turn ? _table.Alice : _table.Bob);
        if (form == Turn)
        {
            tab.Press("Edit");
        }
        return tab.Type(form, text);
    }

    private static string SendOf(string form) => form switch { Action => Submit, Shorter => SaveShorter, Turn => SaveTurn, _ => "Send" };

    private async Task<string> SentAsync(string form)
    {
        var round = await _table.Round(_table.Bob);
        return form switch
        {
            Action => round.MyAction?.Text ?? "",
            Shorter => round.MyAction!.Condensed!.Text!,
            Turn => _table.TurnText(0)!,
            _ => string.Join('|', Messages()),
        };
    }

    // ---- Kept until sent or discarded

    public static TheoryData<string, string> FormsAndRebuilds()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in new[] { Action, Shorter, Ooc, Turn })
        {
            foreach (var how in new[] { "another page", "language", "reload" })
            {
                data.Add(form, how);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(FormsAndRebuilds))]
    public async Task Unsent_text_is_back_after_the_page_was_rebuilt_and_gone_once_it_is_sent(string form, string how)
    {
        var tab = await TypedAsync(form, "Typed here.");
        var before = await SentAsync(form);
        Assert.True(tab.WarnsOnClosing);
        tab.Heard();

        tab = Rebuild(tab, how);
        Assert.Equal(before, await SentAsync(form));
        if (form == Turn)
        {
            // The turn is there to be read, and the editor opens again when the host asks for it.
            Assert.Contains("You have unsaved changes to this turn.", tab.Page);
            Assert.False(Shows(tab, Turn));
            tab.Press(Continue);
        }
        else
        {
            // A shorter version is saved, not sent.
            var back = form == Shorter ? "Your unsaved changes are back." : Back;
            Assert.Contains(back, tab.Page);
            Assert.Contains(back, tab.Heard());
        }
        Assert.Equal("Typed here.", tab.Value(form));
        tab.Press(SendOf(form));
        Hear(tab);

        Assert.Equal("Typed here.", await SentAsync(form));
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
        tab = Rebuild(tab, how);
        Assert.Empty(tab.SessionStorage);
        Assert.DoesNotContain(Back, tab.Page);
        Assert.DoesNotContain("nsaved changes", tab.Page);
        Assert.Equal("", Kept(tab));
    }

    [Theory]
    [InlineData(Action, "")]
    [InlineData(Shorter, "MADE-SHORTER")]
    [InlineData(Ooc, "")]
    [InlineData(Turn, "The tide turns.")]
    public async Task Discarding_brings_back_what_is_saved(string form, string saved)
    {
        var tab = await TypedAsync(form, "Typed here.");
        if (form == Ooc)
        {
            // A chat message says nothing of itself while it is typed.
            Assert.False(tab.Offers(Discard));
            tab = Rebuild(tab, "reload");
        }
        tab.Press(Discard).Press(Sure);

        Assert.Equal(saved, tab.Value(form));
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.Offers(Discard));
    }

    [Fact]
    public async Task Text_that_comes_back_neither_takes_the_focus_nor_moves_the_page()
    {
        await _table.ActOk(_table.Alice, 1, "Corin waits.");
        await MoveOnAsync(1);
        var plain = Open(_table.Bob);
        plain.Heard();
        var (focus, scrolled) = (plain.Focused, plain.Run("return scrollY;"));

        var tab = Open(_table.Bob).Type(Action, "Typed here.").Type(Ooc, "Typed there.");
        tab = Rebuild(tab, "reload");
        tab.Heard();

        Assert.Equal(("Typed here.", "Typed there."), (tab.Value(Action), tab.Value(Ooc)));
        Assert.Equal((focus, scrolled), (tab.Focused, tab.Run("return scrollY;")));
        Assert.Equal("h3: Round 1", tab.Focused);
    }

    [Fact]
    public async Task Nothing_typed_reaches_anybody_else()
    {
        var tab = Open(_table.Bob).Type(Action, "BOBS-SECRET-ACTION").Type(Ooc, "BOBS-SECRET-MESSAGE");
        tab = Rebuild(tab, "reload");
        Hear(tab);
        await MoveOnAsync(1);
        Hear(tab);

        Assert.DoesNotContain("SECRET", Hear(Open(_table.Alice)).Page);
        Assert.Equal(0, Requests(tab, ActionUrl) + Requests(tab, OocUrl));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE adventure_id = $id AND data LIKE '%SECRET%'", _table.Id));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM actions WHERE text LIKE '%SECRET%'"));
    }

    // ---- An action belongs to a round

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_action_typed_for_a_round_that_has_moved_on_says_so_and_is_sent_only_after_asking(bool away)
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        if (away)
        {
            tab.Hash = "#/account";
        }
        await MoveOnAsync(1);
        if (away)
        {
            tab = Rebuild(tab, "reload");
            tab.Hash = Feed;
        }
        else
        {
            tab.Heard();
            Hear(tab);
        }

        const string says = "You wrote this text for round 1 and did not send it. Now it is round 2.";
        Assert.Equal("I bar the door.", tab.Value(Action));
        Assert.Contains(says, tab.Page);
        Assert.Contains(says, tab.Heard());

        tab.Press(Submit);
        Assert.Null((await _table.Round(_table.Bob)).MyAction);
        Assert.Contains("Really send for round 2?", tab.Heard());
        tab.PassSecond().Press("Really send for round 2?");
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
        Assert.DoesNotContain(says, tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task A_page_that_has_not_heard_of_the_new_round_sends_nothing_for_it()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        await MoveOnAsync(1);

        tab.Press(Submit);

        Assert.Equal(0, Requests(tab, ActionUrl));
        Assert.Contains("You wrote this text for round 1", tab.Page);
        tab.Press(Submit).PassSecond().Press("Really send for round 2?");
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task The_press_that_raised_the_question_does_not_answer_it()
    {
        const string sure = "Really send for round 2?";
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        await MoveOnAsync(1);
        Hear(tab);

        // Two presses in a row, as someone in a hurry makes them.
        tab.Press(Submit).Press(sure);
        // The second click of a slow double click, and Enter held on the button.
        tab.PassSecond().Run($"press('{sure}', 0, 2);");
        Assert.Equal("true", tab.Run($"return pressable('{sure}')[0].dispatch('keydown', {{ key: 'Enter', repeat: true }}).defaultPrevented;"));
        Assert.Equal(0, Requests(tab, ActionUrl));
        Assert.True(tab.Offers(sure));

        Assert.Equal("false", tab.Run($"return pressable('{sure}')[0].dispatch('keydown', {{ key: 'Enter', repeat: false }}).defaultPrevented;"));
        tab.Press(sure);
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task Another_round_after_the_question_is_asked_for_again()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        await MoveOnAsync(1);
        Hear(tab).Press(Submit).PassSecond();
        Assert.True(tab.Offers("Really send for round 2?"));
        await MoveOnAsync(2);
        Hear(tab).PassSecond();

        Assert.False(tab.Offers("Really send for round 2?"));
        tab.Press(Submit);
        Assert.Null((await _table.Round(_table.Bob)).MyAction);
        tab.PassSecond().Press("Really send for round 3?");
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task The_question_for_a_round_does_not_count_for_the_next_character()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        await MoveOnAsync(1);
        Hear(tab).Press(Submit).PassSecond();
        Assert.True(tab.Offers("Really send for round 2?"));
        // The character died, and its player built a new one in another tab.
        tab.Run(ChangedRound("{ myCharacterId: 999 }"));
        await _table.ActOk(_table.Alice, 2, "Corin waits.");
        Hear(tab).PassSecond();

        Assert.False(tab.Offers("Really send for round 2?"));
        tab.Press(Submit);
        Assert.Equal(0, Requests(tab, ActionUrl));
        Assert.True(tab.Offers("Really send for round 2?"));
    }

    /// <summary>From now on the round the page gets is changed like this; <c>changed</c> changes it otherwise later.</summary>
    private static string ChangedRound(string changes) =>
        $$"""
        const now = fetch;
        globalThis.changed = {{changes}};
        globalThis.fetch = async (url, init) => {
          const answer = await now(url, init);
          if (!url.endsWith('/round')) return answer;
          const round = await answer.json();
          return { ...answer, json: async () => ({ ...round, ...changed }) };
        };
        """;

    [Fact]
    public async Task An_answer_about_the_round_before_does_not_bring_that_round_back()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        tab.Run(LateAnswer("PUT"));
        tab.Press(Submit);
        await MoveOnAsync(1);
        Hear(tab);
        tab.Run("answered();");

        Assert.Equal("Round 2", tab.Run("return document.getElementById('phase-title')?.textContent ?? document.getElementById('app').querySelector('[id=\"phase-title\"]').textContent;"));
        Assert.Equal("", tab.Value(Action));
        Assert.True(tab.Offers(Submit));
    }

    /// <summary>The server gets the page's next request of this kind at once, and the page the answer at <c>answered()</c>, or never, at <c>lost()</c>.</summary>
    private static string LateAnswer(string method) =>
        $$"""
        const now = fetch;
        globalThis.fetch = (url, init) => {
          const answer = now(url, init);
          if (init?.method !== '{{method}}') return answer;
          globalThis.fetch = now;
          return new Promise((resolve, reject) => { globalThis.answered = () => resolve(answer); globalThis.lost = () => reject(new TypeError('connection lost')); });
        };
        """;

    [Fact]
    public async Task Text_written_anew_for_the_new_round_is_sent_at_once()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        await MoveOnAsync(1);
        Hear(tab);

        tab.Type(Action, "").Type(Action, "I run.");
        Assert.DoesNotContain("You wrote this text for round 1", tab.Page);
        tab.Press(Submit);

        Assert.Equal("I run.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task While_the_player_cannot_act_the_page_says_that_the_text_is_kept()
    {
        const string kept = "Your unsent text is kept.";
        var written = new TaskCompletionSource();
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        Assert.DoesNotContain(kept, tab.Page);
        _writing = written.Task;
        (await _table.ForceTurn()).EnsureSuccessStatusCode();
        await _table.WaitForPhaseAsync(1, "writing");
        tab.Heard();
        tab.Run("named('action').focus();");
        Hear(tab);

        Assert.False(Shows(tab, Action));
        Assert.Equal("h2: Round 1", tab.Focused, ignoreCase: true);
        Assert.Contains(kept, tab.Page);
        Assert.Contains(kept, tab.Heard());
        tab = Rebuild(tab, "reload");
        Assert.Contains(kept, tab.Page);
        written.SetResult();
        await _table.WaitForPhaseAsync(2, "players");
        Hear(tab);
        Assert.DoesNotContain(kept, tab.Page);
        Assert.Equal("I bar the door.", tab.Value(Action));

        (await _table.Lifecycle("pause")).EnsureSuccessStatusCode();
        Hear(tab);
        Assert.Contains(kept, tab.Page);
        tab.Press(Discard).Press(Sure);
        Assert.Empty(tab.SessionStorage);
        Assert.DoesNotContain(kept, tab.Page);
        (await _table.Lifecycle("resume")).EnsureSuccessStatusCode();
        Hear(tab);
        Assert.Equal("", tab.Value(Action));
    }

    [Fact]
    public async Task An_action_changed_on_another_device_is_only_replaced_knowingly()
    {
        var tab = Open(_table.Bob).Type(Action, "Typed here.");
        await _table.ActOk(_table.Bob, 1, "Sent from the phone.");
        Hear(tab);

        Assert.Equal("Typed here.", tab.Value(Action));
        Assert.Contains("Another text for this round has been sent in the meantime", tab.Page);
        tab.Press(Discard).Press(Sure);
        Assert.Equal("Sent from the phone.", tab.Value(Action));
        tab.Type(Action, "Typed again.").Press("Save changes");
        Assert.Equal("Typed again.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    // ---- Sent once, and never back

    [Theory]
    [InlineData(Action)]
    [InlineData(Ooc)]
    public async Task Text_whose_answer_was_lost_does_not_come_back_once_it_arrived(string form)
    {
        // As the server cleans it.
        var tab = Open(_table.Bob).Type(form, "  I bar the door.\n");
        if (form == Action)
        {
            await _table.ActOk(_table.Bob, 1, "  I bar the door.\n");
        }
        else
        {
            (await _table.Bob.PostAsJsonAsync($"/api/adventures/{_table.Id}/ooc", new { text = "  I bar the door.\n" })).EnsureSuccessStatusCode();
        }

        var copy = new Dictionary<string, string>(tab.SessionStorage);
        Hear(tab);
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.Offers(Discard));
        Assert.Equal(form == Action ? "I bar the door." : "", tab.Value(form).Trim());

        // Reloaded in the middle.
        tab = Open(_table.Bob, copy);
        Assert.Empty(tab.SessionStorage);
        Assert.DoesNotContain(Back, tab.Page);

        // Reloaded when the round had moved on.
        await MoveOnAsync(1);
        tab = Open(_table.Bob, copy);
        Assert.Empty(tab.SessionStorage);
        Assert.Equal("", tab.Value(form));
        Assert.DoesNotContain("You wrote this text for round 1", tab.Page);
    }

    [Theory]
    [InlineData(Action)]
    [InlineData(Ooc)]
    public async Task Text_sent_from_one_tab_is_no_draft_in_the_other(string form)
    {
        var first = Open(_table.Bob).Type(form, "I bar the door.");
        // Duplicating a tab copies its storage.
        var second = Open(_table.Bob, first.SessionStorage);
        Assert.Equal("I bar the door.", second.Value(form));

        first.Press(SendOf(form));
        Hear(second);

        Assert.Empty(first.SessionStorage);
        Assert.Empty(second.SessionStorage);
        Assert.False(second.Offers(Discard));
        Assert.Equal("I bar the door.", await SentAsync(form));
    }

    [Theory]
    [InlineData(Action)]
    [InlineData(Ooc)]
    public async Task A_slow_answer_sends_nothing_twice_and_brings_nothing_back(string form)
    {
        var url = form == Action ? ActionUrl : OocUrl;
        var tab = Open(_table.Bob).Type(form, "I bar the door.");
        tab.Run($"requests.length = 0; hold = '{url}';");
        tab.Press(SendOf(form));
        tab = Rebuild(tab, "another page");
        Assert.Equal("I bar the door.", tab.Value(form));
        tab.Press(SendOf(form));
        Assert.Contains("still being sent", tab.Page);
        tab.Run("release();");
        Hear(tab);

        Assert.Equal(1, Requests(tab, url));
        Assert.Equal("I bar the door.", await SentAsync(form));
        Assert.Empty(tab.SessionStorage);
        Assert.DoesNotContain("still being sent", tab.Page);
        Assert.Equal(form == Action ? "I bar the door." : "", tab.Value(form));
    }

    [Fact]
    public async Task What_is_typed_while_a_text_is_being_sent_stays()
    {
        var tab = Open(_table.Bob).Type(Ooc, "One.");
        tab.Run($"hold = '{OocUrl}';");
        tab.Press("Send").Type(Ooc, "Two.");
        tab.Run("release();");
        Hear(tab);
        Assert.Equal("Two.", tab.Value(Ooc));

        tab.Type(Action, "I bar");
        tab.Run($"hold = '{ActionUrl}';");
        tab.Press(Submit).Type(Action, "I bar the door.");
        tab.Run("release();");
        Hear(tab);

        Assert.Equal("I bar the door.", tab.Value(Action));
        Assert.Contains(Unsent, tab.Page);
        Assert.DoesNotContain("Another text for this round", tab.Page);
        tab.Press("Save changes").Press("Send");
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
        Assert.Equal(["One.", "Two."], Messages());
    }

    [Fact]
    public void The_same_message_can_be_sent_again()
    {
        var tab = Open(_table.Bob).Type(Ooc, "ok").Press("Send");
        Hear(tab);
        tab.Type(Ooc, "ok");
        Hear(tab);
        tab = Rebuild(tab, "reload");
        Assert.Equal("ok", tab.Value(Ooc));
        tab.Press("Send");

        Assert.Equal(["ok", "ok"], Messages());
    }

    [Fact]
    public void The_same_message_written_before_the_first_one_came_back_stays()
    {
        var tab = Open(_table.Bob).Type(Ooc, "ok").Press("Send").Type(Ooc, "ok");
        Hear(tab);
        Assert.Equal("ok", tab.Value(Ooc));

        // Sent, and typed on while the message comes before the answer.
        tab.Press("Send").Type(Ooc, "one");
        tab.Run($"const post = fetch; globalThis.fetch = (url, init) => {{ const answer = post(url, init); return init?.method === 'POST' ? new Promise((resolve) => {{ globalThis.answered = () => resolve(answer); }}) : answer; }};");
        tab.Press("Send").Type(Ooc, "two");
        Hear(tab);
        tab.Run("answered();");
        Assert.Equal("two", tab.Value(Ooc));

        Assert.Equal(["ok", "ok", "one"], Messages());
    }

    [Fact]
    public void A_message_that_arrived_though_the_answer_was_lost_leaves_no_error()
    {
        var tab = Open(_table.Bob).Type(Ooc, "I am late.");
        tab.Run("const post = fetch; globalThis.fetch = async (url, init) => { const answer = await post(url, init); if (init?.method !== 'POST') return answer; await new Promise((resolve) => { globalThis.lost = resolve; }); throw new TypeError('connection lost'); };");
        tab.Press("Send");
        Hear(tab);
        Assert.Equal("I am late.", tab.Value(Ooc));
        tab.Run("lost();");

        Assert.Equal("", tab.Value(Ooc));
        Assert.Equal("0", tab.Run("return document.getElementById('app').querySelectorAll('.msg-error').length;"));
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_message_whose_answer_was_lost_is_not_posted_again_while_the_stream_is_down_too(bool arrived)
    {
        var tab = Open(_table.Bob).Type(Ooc, "I am late.");
        if (arrived)
        {
            tab.Run(LateAnswer("POST"));
            tab.Press("Send").Run("lost();");
        }
        else
        {
            tab.Run("offline = true;");
            tab.Press("Send");
        }
        Assert.Equal("1", tab.Run("return document.getElementById('app').querySelectorAll('.msg-error').length;"));

        // Still offline: the page cannot look, so it does not post.
        tab.Run("offline = true; requests.length = 0;");
        tab.Press("Send");
        Assert.Equal(0, Requests(tab, OocUrl));
        Assert.Equal("I am late.", tab.Value(Ooc));
        tab.Run("offline = false;");
        tab.Press("Send");

        Assert.Equal(["I am late."], Messages());
        Assert.Equal("", tab.Value(Ooc));
        Assert.Equal("0", tab.Run("return document.getElementById('app').querySelectorAll('.msg-error').length;"));
        Assert.Empty(tab.SessionStorage);
        // The same words once more are another message.
        tab.Type(Ooc, "I am late.").Press("Send");
        Assert.Equal(["I am late.", "I am late."], Messages());
    }

    [Fact]
    public void A_text_refused_while_the_user_was_away_says_why()
    {
        var tab = Open(_table.Bob).Type(Action, "\u200b");
        tab.Run($"hold = '{ActionUrl}';");
        tab.Press(Submit);
        tab.Hash = "#/account";
        tab.Run("release();");
        tab.Hash = Feed;

        Assert.Contains("Not sent: ", tab.Page);
    }

    // ---- The host's edit of a DM turn

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task While_the_edit_window_is_open_the_page_never_says_that_it_closed(string how)
    {
        var tab = Rebuild(await TypedAsync(Turn, "The host's own words."), how);

        Assert.True(tab.Offers(Continue));
        Assert.Equal("", Kept(tab));
        Assert.DoesNotContain("The edit window closed", tab.Page);
    }

    [Theory]
    [InlineData("editing")]
    [InlineData("closed")]
    [InlineData("away")]
    public async Task When_the_edit_window_closes_the_hosts_text_can_still_be_read_and_copied(string how)
    {
        var tab = await TypedAsync(Turn, "The host's own words.");
        if (how == "closed")
        {
            tab.PressIn(Turn, "Back");
            Assert.Contains("The tide turns.", tab.Page);
        }
        else if (how == "away")
        {
            tab.Hash = "#/account";
        }
        else
        {
            tab.Run("named('turn').focus();");
        }
        await _table.ActOk(_table.Bob, 1, "I sail.");
        tab.Heard();
        if (how == "away")
        {
            tab.Hash = Feed;
        }
        else
        {
            Hear(tab);
        }

        Assert.Equal("The host's own words.", Kept(tab));
        Assert.Contains("The edit window closed before you saved: the turn is final.", tab.Page);
        Assert.Contains("The tide turns.", tab.Page);
        Assert.False(Shows(tab, Turn));
        Assert.False(tab.Offers(Continue));
        if (how != "away")
        {
            // It changes in place, wherever the host is on the page.
            Assert.Contains("The edit window closed before you saved: the turn is final.", tab.Heard());
        }
        if (how == "editing")
        {
            Assert.Equal("true", tab.Run("return document.activeElement.isConnected && document.activeElement.value === \"The host's own words.\";"));
        }
        tab.Run("navigator.clipboard = { writeText: async (text) => { globalThis.copied = text; } };");
        tab.Press(Copy);
        Assert.Equal("The host's own words.", tab.Run("return copied;"));

        // Also rounds later, when the turn is no longer among those shown.
        for (var round = 1; round <= 3; round++)
        {
            await MoveOnAsync(round);
        }
        tab = Rebuild(tab, "reload");
        Assert.Equal("The host's own words.", Kept(tab));
        Assert.Contains("Your text for the opening: The edit window closed", tab.Page);
        tab.Press("Show the opening");
        Assert.Equal("The host's own words.", Kept(tab));
        tab.Press(DiscardText).Press(Sure);
        Assert.Equal("", Kept(tab));
        Assert.Empty(tab.SessionStorage);
        Assert.Equal("The tide turns.", _table.TurnText(0));
    }

    [Fact]
    public async Task An_editor_with_nothing_typed_leaves_the_keyboard_at_the_turn()
    {
        var tab = Open(_table.Alice).Press("Edit");
        tab.Run("named('turn').focus();");
        await _table.ActOk(_table.Bob, 1, "I sail.");
        Hear(tab);

        Assert.False(Shows(tab, Turn));
        Assert.Equal("", Kept(tab));
        Assert.Equal("h3: Opening", tab.Focused, ignoreCase: true);
    }

    [Fact]
    public async Task The_host_can_save_again_before_the_stream_has_brought_the_first_save()
    {
        var tab = await TypedAsync(Turn, "One.");
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/turn';");
        tab.Press(SaveTurn).Type(Turn, "One. Two.").Run("release();");
        tab.Press(SaveTurn);

        Assert.Equal("One. Two.", _table.TurnText(0));
        Assert.False(tab.Offers(Discard));
        Hear(tab);
        Assert.False(Shows(tab, Turn));
        Assert.Contains("One. Two.", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_that_was_saved_though_the_answer_was_lost_closes_the_editor(bool streamFirst)
    {
        // The server writes the tag line in its own way.
        var tab = await TypedAsync(Turn, "The host's own words.\n\n[[hp: Mira|-1]]");
        tab.Run(LateAnswer("PUT"));
        tab.Press(SaveTurn);
        if (streamFirst)
        {
            Hear(tab);
        }
        Assert.True(Shows(tab, Turn));
        tab.Run("lost();");
        if (!streamFirst)
        {
            Assert.True(Shows(tab, Turn));
            Hear(tab);
        }

        Assert.False(Shows(tab, Turn));
        Assert.Contains("The host's own words.", tab.Page);
        Assert.DoesNotContain("new version", tab.Page);
        Assert.Empty(tab.SessionStorage);
        await _table.ActOk(_table.Bob, 1, "I sail.");
        Hear(tab);
        Assert.Equal("", Kept(tab));
    }

    [Fact]
    public async Task The_editor_stops_saying_that_the_dm_is_rewriting_once_it_is_done()
    {
        const string rewriting = "The DM is rewriting the last turn.";
        var written = new TaskCompletionSource();
        var tab = await TypedAsync(Turn, "The host's own words.");
        _writing = written.Task;
        (await _table.Regenerate(0)).EnsureSuccessStatusCode();
        tab.Press(SaveTurn);
        Assert.Contains(rewriting, tab.Page);
        written.SetResult();
        await _table.WaitForPhaseAsync(1, "players");
        Hear(tab);

        Assert.DoesNotContain(rewriting, tab.Page);
        Assert.Equal("The host's own words.", tab.Value(Turn));
    }

    [Fact]
    public async Task An_edit_that_was_saved_is_not_offered_when_the_window_closes()
    {
        var tab = await TypedAsync(Turn, "The host's own words.\n\n[[hp: Mira | -1]]");
        var copy = new Dictionary<string, string>(tab.SessionStorage);
        tab.Press(SaveTurn);
        // Reloaded before the answer came.
        var reloaded = Open(_table.Alice, copy);
        Assert.Empty(reloaded.SessionStorage);
        Assert.False(reloaded.Offers(Continue));
        await _table.ActOk(_table.Bob, 1, "I sail.");
        Hear(tab);
        reloaded = Open(_table.Alice, copy);

        Assert.Equal(("", ""), (Kept(tab), Kept(reloaded)));
        Assert.Empty(reloaded.SessionStorage);
        Assert.Equal("The host's own words.", _table.TurnText(0));
    }

    [Fact]
    public async Task A_new_version_of_the_turn_is_shown_beside_the_hosts_text_and_only_the_next_save_replaces_it()
    {
        var tab = await TypedAsync(Turn, "The host's own words.");
        (await _table.EditTurn(0, "Edited elsewhere.")).EnsureSuccessStatusCode();

        // Not heard yet: the server refuses it.
        tab.Press(SaveTurn);
        Assert.Equal("Edited elsewhere.", _table.TurnText(0));
        Hear(tab);
        Assert.Contains("This turn has changed since you began.", tab.Page);
        Assert.Contains("Edited elsewhere.", tab.Page);
        Assert.Equal("The host's own words.", tab.Value(Turn));

        tab.Press(SaveTurn);
        Hear(tab);
        Assert.Equal("The host's own words.", _table.TurnText(0));
        Assert.False(Shows(tab, Turn));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task What_the_host_types_while_the_turn_is_being_saved_stays_and_the_saved_turn_is_no_news()
    {
        // The server writes the tag line in its own way.
        const string tag = "\n\n[[hp: Mira|-1]]";
        var tab = await TypedAsync(Turn, "One." + tag);
        tab.Run($"hold = 'PUT /api/adventures/{_table.Id}/turn';");
        tab.Press(SaveTurn).Type(Turn, "One. Two." + tag);
        tab.Run("release();");
        Hear(tab);

        Assert.Equal("One.", _table.TurnText(0));
        Assert.Equal("One. Two." + tag, tab.Value(Turn));
        Assert.Contains("You have unsaved changes.", tab.Page);
        Assert.DoesNotContain("new version", tab.Page);
        tab.Press(SaveTurn);
        Hear(tab);
        Assert.Equal("One. Two.", _table.TurnText(0));
        Assert.False(Shows(tab, Turn));
        Assert.Empty(tab.SessionStorage);
    }

    // ---- The shorter version

    [Fact]
    public async Task A_shorter_version_not_saved_in_time_can_still_be_read_and_is_never_sent_for_the_next_round()
    {
        var tab = await TypedAsync(Shorter, "I sail, in short.");
        await MoveOnAsync(1);
        tab.Heard();
        tab.Run("named('condensed').focus();");
        Hear(tab);

        Assert.Equal("I sail, in short.", Kept(tab));
        Assert.Contains("The DM turn of round 1 started before you saved your shorter version.", tab.Page);
        Assert.Contains("The DM turn of round 1 started before you saved your shorter version.", tab.Heard());
        Assert.Equal("h2: Round 2", tab.Focused, ignoreCase: true);
        await _table.ActOk(_table.Bob, 2, LongAction("I land."));
        await _table.WaitForCondensedAsync(_table.Bob);
        tab = Rebuild(tab, "reload");
        Assert.Equal("MADE-SHORTER", tab.Value(Shorter));
        Assert.Equal("I sail, in short.", Kept(tab));
        tab.Press(DiscardText).Press(Sure);
        Assert.Equal("", Kept(tab));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task A_shorter_version_that_was_saved_is_not_offered_when_the_round_has_moved_on()
    {
        var tab = await TypedAsync(Shorter, "I sail, in short.");
        var copy = new Dictionary<string, string>(tab.SessionStorage);
        (await _table.Condense(_table.Bob, 1, "I sail, in short.")).EnsureSuccessStatusCode();
        await MoveOnAsync(1);

        Assert.Equal("", Kept(Hear(tab)));
        Assert.Empty(tab.SessionStorage);
        tab = Open(_table.Bob, copy);
        Assert.Equal("", Kept(tab));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task A_shorter_version_typed_for_an_earlier_text_of_the_action_is_only_saved_knowingly()
    {
        var tab = await TypedAsync(Shorter, "I sail, in short.");
        await _table.ActOk(_table.Bob, 1, LongAction("I stay."));
        await _table.WaitForCondensedAsync(_table.Bob);

        // Nothing tells the page of an action that was changed on another device; the save finds out.
        tab.Press(SaveShorter);
        Assert.Equal("MADE-SHORTER", await SentAsync(Shorter));
        Assert.Equal("I sail, in short.", tab.Value(Shorter));
        Assert.Contains("What the DM will read has changed since you began", tab.Page);

        // Short enough to be read whole.
        await _table.ActOk(_table.Bob, 1, "I stay.");
        tab.Press(SaveShorter);
        Hear(tab);
        Assert.Equal("I sail, in short.", Kept(tab));
        Assert.Contains("needs no shorter version", tab.Page);
    }

    [Fact]
    public async Task The_page_leaves_a_kept_shorter_version_alone_while_the_round_goes_on()
    {
        var tab = await TypedAsync(Shorter, "I sail, in short.");
        await MoveOnAsync(1);
        Hear(tab);
        // Putting the same nodes in again takes the focus and the selection from them.
        tab.Run("const kept = document.getElementById('app').querySelector('.kept-text').parentNode; globalThis.redrawn = 0; const put = kept.replaceChildren; kept.replaceChildren = function (...c) { redrawn += 1; put.apply(this, c); };");
        await _table.ActOk(_table.Alice, 2, "Corin waits.");
        Hear(tab);

        Assert.Equal("0", tab.Run("return redrawn;"));
        Assert.Equal("I sail, in short.", Kept(tab));
    }

    [Fact]
    public async Task While_a_new_shorter_version_is_made_the_page_says_that_the_users_own_is_kept()
    {
        const string kept = "Your own shorter version is not saved yet, and it is kept.";
        var made = new TaskCompletionSource();
        var tab = await TypedAsync(Shorter, "I sail, in short.");
        Assert.DoesNotContain(kept, tab.Page);
        _condensing = made.Task;
        tab.Type(Action, LongAction("I stay.")).Heard();
        tab.Press("Save changes");

        Assert.False(Shows(tab, Shorter));
        Assert.Contains(kept, tab.Page);
        Assert.Contains(kept, tab.Heard());
        made.SetResult();
        await _table.WaitForCondensedAsync(_table.Bob);
        tab.PassSecond().PassSecond();
        Assert.DoesNotContain(kept, tab.Page);
        Assert.Equal("I sail, in short.", tab.Value(Shorter));
    }

    // ---- Dropped

    [Theory]
    [InlineData("deleted")]
    [InlineData("finished and deleted")]
    [InlineData("removed")]
    public async Task Nothing_is_left_once_the_adventure_is_gone(string how)
    {
        var tab = Open(_table.Bob).Type(Action, "Typed here.").Type(Ooc, "Typed there.");
        var away = Open(_table.Bob).Type(Action, "Typed here.").Type(Ooc, "Typed there.");
        away.Hash = "#/account";
        if (how == "finished and deleted")
        {
            (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
            Hear(tab);
            Assert.NotEmpty(tab.SessionStorage);
        }
        var response = how switch
        {
            "deleted" or "finished and deleted" => await _table.Alice.DeleteAsync($"/api/adventures/{_table.Id}"),
            _ => await _table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{_table.BobMe.Id}/kick", new { }),
        };
        response.EnsureSuccessStatusCode();
        tab.Run("const s = streams.at(-1); s.readyState = 2; s.handlers.error({});");
        away.Hash = Feed;

        Assert.Empty(tab.SessionStorage);
        Assert.Empty(away.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }

    // ---- Finished: nothing can be sent any more, and what was typed stays to be read and copied

    private static string SaysFinished(string form) => form switch
    {
        Action => "Your action for round 1: The adventure was finished before you sent this. You can still read and copy your text here.",
        Shorter => "Your shorter version for round 1: The adventure was finished before you saved this. You can still read and copy your text here.",
        Ooc => "Your chat message: The adventure was finished before you sent this. You can still read and copy your text here.",
        _ => "Your text for the opening: The edit window closed before you saved: the turn is final.",
    };

    [Theory]
    [InlineData(Action)]
    [InlineData(Shorter)]
    [InlineData(Ooc)]
    [InlineData(Turn)]
    public async Task Once_the_adventure_is_finished_the_text_stays_to_be_read_and_copied(string form)
    {
        var says = SaysFinished(form);
        var tab = await TypedAsync(form, "Typed here.");
        tab.Heard();
        tab.Run($"named('{(form == Action ? "action" : form == Shorter ? "condensed" : form)}').focus();");
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);

        Assert.Equal("Typed here.", Kept(tab));
        Assert.Contains(says, tab.Page);
        Assert.Equal(2, tab.Heard().Split(says).Length);
        Assert.False(tab.Offers(SendOf(form)));
        Assert.Equal("true", tab.Run("return document.activeElement === document.getElementById('app').querySelector('.kept-text').querySelector('textarea');"));
        tab.Run("navigator.clipboard = { writeText: async (text) => { globalThis.copied = text; } };");
        tab.Press(Copy);
        Assert.Equal("Typed here.", tab.Run("return copied;"));
        // Nothing more is drawn or said when the page hears of it again.
        tab.Heard();
        Hear(tab);
        Assert.Equal("", tab.Heard());

        foreach (var how in new[] { "another page", "language", "reload" })
        {
            tab = Rebuild(tab, how);
            Assert.Equal("Typed here.", Kept(tab));
            Assert.Contains(says, tab.Page);
            Assert.DoesNotContain(Back, tab.Heard());
        }
        tab.Press(DiscardText).Press(Sure);
        Assert.Equal("", Kept(tab));
        if (form != Turn)
        {
            Assert.Contains("Text discarded.", tab.Heard());
        }
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
        Assert.NotEqual("", tab.Focused);
        Hear(tab);
        Assert.Equal("", Kept(tab));
        Assert.Equal("", Kept(Rebuild(tab, "reload")));
    }

    /// <summary>Where things stand on the page: a box to write in at 340, the text kept from it far below, on a screen of 800.</summary>
    private const string Positions =
        """
        Object.getPrototypeOf(document.body).getBoundingClientRect = function () {
          const top = (this.tag === 'textarea' ? this.attributes.readonly === undefined ? 340 : 1732 : 0) - scrollY;
          return { top, bottom: top + 100, height: 100 };
        };
        """;

    [Theory]
    [InlineData(Turn, false)]
    [InlineData(Turn, true)]
    [InlineData(Action, true)]
    [InlineData(Shorter, true)]
    [InlineData(Ooc, true)]
    public async Task The_kept_text_stands_where_the_user_was_typing_it(string form, bool finish)
    {
        var tab = await TypedAsync(form, "Typed here.");
        tab.Run(Positions + $"named('{(form == Action ? "action" : form == Shorter ? "condensed" : form)}').focus();");
        if (finish)
        {
            (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        }
        else
        {
            await _table.ActOk(_table.Bob, 1, "I sail.");
        }
        Hear(tab);

        Assert.Equal("Typed here.", Kept(tab));
        Assert.Equal("340", tab.Run("return document.activeElement.attributes.readonly === undefined ? 'not there' : document.activeElement.getBoundingClientRect().top;"));
    }

    [Fact]
    public async Task The_chat_stays_where_it_is_when_a_shorter_version_is_kept_above_it()
    {
        var tab = (await TypedAsync(Shorter, "I sail, in short.")).Type(Ooc, "Back soon.");
        // Each text kept in the round's panel moves the chat down.
        tab.Run("""
            const above = () => document.getElementById('app').querySelector('.phase').querySelectorAll('.kept-text').length;
            Object.getPrototypeOf(document.body).getBoundingClientRect = function () {
              const top = (this.tag === 'textarea' ? 599 + 449 * above() : 0) - scrollY;
              return { top, bottom: top + 100, height: 100 };
            };
            named('text').focus();
            """);
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);

        Assert.Equal("I sail, in short. | Back soon.", Kept(tab));
        Assert.Equal("Back soon.: 599", tab.Run("return `${document.activeElement.value}: ${document.activeElement.getBoundingClientRect().top}`;"));
    }

    [Fact]
    public async Task What_was_typed_is_shown_though_the_round_cannot_be_loaded_when_the_page_opens()
    {
        var tab = (await TypedAsync(Shorter, "I sail, in short.")).Type(Action, "I bar the door.");
        var copy = new Dictionary<string, string>(tab.SessionStorage);
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        tab = Open(_table.Bob, copy);
        tab.Hash = "#/account";
        tab.Run("const now = fetch; globalThis.fetch = (url, init) => (url.endsWith('/round') ? Promise.reject(new TypeError('Failed to fetch')) : now(url, init));");
        tab.Hash = Feed;

        Assert.Equal("I bar the door. | I sail, in short.", Kept(tab));
        Assert.True(tab.Offers(Copy));
    }

    [Fact]
    public async Task The_rounds_panel_is_whole_again_should_the_adventure_go_on_after_all()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);
        Assert.False(tab.Page.Contains("Player phase", StringComparison.Ordinal));

        // As after a backup from before the end was restored.
        tab.Run(ChangedRound("{ phase: 'players' }"));
        tab.Receive([("adventure_state", """{"state":"active","at":"2026-12-23T20:00:00Z"}""", 999_999)]);

        Assert.Contains("Player phase", tab.Page);
        Assert.Contains("Not acted yet", tab.Page);
        Assert.Equal("I bar the door.", tab.Value(Action));
        Assert.Equal("", Kept(tab));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_player_who_was_elsewhere_finds_everything_they_typed_and_only_they_do(bool host)
    {
        var (who, other) = host ? (_table.Alice, _table.Bob) : (_table.Bob, _table.Alice);
        var tab = Open(who).Type(Action, "I bar the door.").Type(Ooc, "Back soon.");
        tab.Hash = "#/account";
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        // The adventure list tells the page that it is finished.
        tab.Hash = "#/";
        tab.Hash = Feed;

        Assert.Equal("I bar the door. | Back soon.", Kept(tab));
        Assert.Contains("Not sent", tab.Page);
        Assert.False(Shows(tab, Action));
        Assert.False(tab.Offers("Send"));
        tab.Press(DiscardText).Press(Sure);
        Assert.Equal("Back soon.", Kept(tab));
        Assert.Contains("Text discarded.", tab.Page);
        Assert.Equal("", Kept(Open(other)));
        Assert.DoesNotContain("Not sent", Open(other).Page);
        Assert.Empty(Messages());
    }

    [Fact]
    public async Task What_was_typed_elsewhere_in_the_adventure_goes_at_its_end()
    {
        var tab = Open(_table.Alice);
        tab.Hash = $"#/adventures/{_table.Id}/codex";
        tab.Press("New card").Type("description", "Foggy.");
        tab.Hash = Feed;
        tab.Type(Action, "I bar the door.");
        Assert.Contains("Foggy.", tab.SessionStorage["gq.drafts"]);
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);

        Assert.DoesNotContain("Foggy.", tab.SessionStorage["gq.drafts"]);
        Assert.Equal("I bar the door.", Kept(tab));
    }

    [Fact]
    public async Task The_text_is_shown_though_the_server_cannot_be_asked_how_the_round_ended()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        tab.Run("offline = true;");
        Hear(tab);

        Assert.Equal("I bar the door.", Kept(tab));
    }

    [Fact]
    public async Task What_was_sent_before_the_end_is_not_shown_as_unsent()
    {
        await _table.ActOk(_table.Bob, 1, LongAction("I sail."));
        await _table.WaitForCondensedAsync(_table.Bob);
        var tab = Open(_table.Bob).Type(Shorter, "I sail, in short.").Type(Ooc, "Back soon.").Type(Action, LongAction("I stay."));
        var copy = new Dictionary<string, string>(tab.SessionStorage);
        (await _table.Condense(_table.Bob, 1, "I sail, in short.")).EnsureSuccessStatusCode();
        (await _table.Bob.PostAsJsonAsync($"/api/adventures/{_table.Id}/ooc", new { text = "Back soon." })).EnsureSuccessStatusCode();
        await _table.ActOk(_table.Bob, 1, LongAction("I stay."));
        await _table.WaitForCondensedAsync(_table.Bob);
        (await _table.Condense(_table.Bob, 1, "I sail, in short.")).EnsureSuccessStatusCode();
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        tab.Heard();
        Hear(tab);

        Assert.Equal("", Kept(tab));
        Assert.DoesNotContain("The adventure was finished before", tab.Heard());
        Assert.Empty(tab.SessionStorage);
        tab = Open(_table.Bob, copy);
        Assert.Equal("", Kept(tab));
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData(Action)]
    [InlineData(Shorter)]
    [InlineData(Ooc)]
    public async Task A_text_being_sent_when_the_adventure_is_finished_is_kept_only_if_it_did_not_arrive(string form)
    {
        var url = form switch { Action => ActionUrl, Shorter => $"PUT /api/adventures/{_table.Id}/action/condensed", _ => OocUrl };
        var tab = await TypedAsync(form, "Too late.");
        tab.Run($"hold = '{url}';");
        tab.Press(SendOf(form));
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);
        Assert.Equal("", Kept(tab));
        tab.Run("release();");
        tab.PassSecond();

        Assert.Equal("Too late.", Kept(tab));
        Assert.Contains(SaysFinished(form), tab.Page);
    }

    [Fact]
    public async Task Text_of_a_character_that_died_can_be_read_and_copied_and_is_back_in_the_box_for_the_next_one()
    {
        var tab = Open(_table.Bob).Type(Action, "I bar the door.");
        tab.Run(ChangedRound("{ myCharacterDead: true }"));
        tab.Heard();
        await _table.ActOk(_table.Alice, 1, "Corin waits.");
        Hear(tab);

        const string says = "Your action for round 1: Your character has died, so it was not sent. You can read and copy your text here. It is back in the action box once you play a character again.";
        Assert.Equal("I bar the door.", Kept(tab));
        Assert.Contains(says, tab.Page);
        Assert.Contains(says, tab.Heard());
        Assert.DoesNotContain("as soon as you can act again", tab.Page);

        tab.Run("changed = { myCharacterId: 999 }; ");
        await MoveOnAsync(1);
        Hear(tab);
        Assert.Equal("", Kept(tab));
        Assert.Equal("I bar the door.", tab.Value(Action));
        Assert.Contains("You wrote this text for another character", tab.Page);
    }

    [Fact]
    public void Signing_out_drops_everything_in_every_tab()
    {
        var first = Open(_table.Bob).Type(Action, "Typed here.");
        var second = Open(_table.Bob).Type(Ooc, "Typed there.");

        first.Press("Sign out");
        first.TellOtherTabs();

        Assert.Empty(first.SessionStorage);
        Assert.Empty(second.SessionStorage);
    }

    [Fact]
    public async Task The_words_are_german_in_the_german_ui()
    {
        (await _table.Bob.PutAsJsonAsync("/api/auth/me/language", new { language = "de" })).EnsureSuccessStatusCode();
        var tab = Open(_table.Bob).Type(Action, "Ich verriegle die Tür.");
        Assert.Contains("Dieser Text ist noch nicht abgeschickt.", tab.Page);
        await MoveOnAsync(1);
        Hear(tab);

        Assert.Contains("Du hast diesen Text für Runde 1 geschrieben und nicht abgeschickt. Jetzt läuft Runde 2.", tab.Page);
        Assert.True(tab.Press("Handlung abschicken").Offers("Wirklich für Runde 2 abschicken?"));

        tab.Type(Ooc, "Bis gleich.");
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        Hear(tab);
        const string says = "Das Abenteuer wurde beendet, bevor du das abgeschickt hast. Du kannst deinen Text hier noch lesen und kopieren.";
        Assert.Contains($"Deine Handlung für Runde 1: {says}", tab.Page);
        Assert.Contains($"Deine Chat-Nachricht: {says}", tab.Page);
    }
}
