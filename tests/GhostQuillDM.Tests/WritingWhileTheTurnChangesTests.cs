using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Somebody writes on the playing page while what stands above their box changes (#148, spec §8 "Feed screen"): the box stays where it is on the screen,
/// with the cursor in it, and while the DM rewrites the newest turn only sending waits. The real web UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class WritingWhileTheTurnChangesTests : IAsyncLifetime
{
    private const string Action = "action-text";
    private const string Submit = "Submit action";
    private const string Waits = "You can go on writing, and send your action once it is done.";
    private const string Rewritten = "The turn you are answering has changed. Read it before you send your action.";
    private const string Again = "You can send your action again.";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Table _table = null!;
    /// <summary>While it is not done, the DM is writing.</summary>
    private Task _writing = Task.CompletedTask;
    private Func<Microsoft.AspNetCore.Http.HttpContext, Task> _next = Reply("The tide turns.");

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, async context =>
        {
            await Task.WhenAny(_writing, _over.Task);
            await _next(context);
        });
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

    /// <summary>
    /// A stand-in for the layout: everything stands below each other, a box is 100 px high, and each letter that can be seen takes a pixel. The header is 100 px high.
    /// </summary>
    private const string Layout = """
        const heightOf = (node) => (node instanceof Text ? node.data.length : node.hidden || isFolded(node) ? 0 : node.tag === 'textarea' ? 100 : node.childNodes.reduce((sum, c) => sum + heightOf(c), 0));
        const topOf = (node) => { let y = 0; for (let n = node; n.parentNode; n = n.parentNode) for (const c of n.parentNode.childNodes) { if (c === n) break; y += heightOf(c); } return y; };
        Element.prototype.getBoundingClientRect = function () {
          if (this.classes.has('topbar')) return { top: 0, bottom: 100, height: 100 };
          if (!this.isConnected || !shown(this)) return { top: 0, bottom: 0, height: 0 };
          const [top, height] = [topOf(this) - scrollY, heightOf(this)];
          return { top, bottom: top + height, height };
        };
        """;

    private BrowserTab Open(HttpClient who, Dictionary<string, string>? sessionStorage = null)
    {
        var tab = new BrowserTab(new SimulatedBrowser(who), $"#/adventures/{_table.Id}/feed", sessionStorage, Layout);
        _tabs.Add(tab);
        tab.Heard();
        return tab;
    }

    /// <summary>The user writes in the box with this name or id, which stands 420 px down the screen.</summary>
    private static BrowserTab Write(BrowserTab tab, string text, string name = Action)
    {
        tab.Run($"globalThis.box = named('{name}'); box.focus(); scrollY += box.getBoundingClientRect().top - 420;");
        tab.Type(name, text);
        // Its note that the text has not been sent.
        tab.Heard();
        return tab;
    }

    /// <summary>Whether the box is the one they wrote in, where it was, with the cursor in it and so with the selection.</summary>
    private static string Box(BrowserTab tab) =>
        tab.Run("return [document.activeElement === box, shown(box), box.getBoundingClientRect().top].join(' ');");

    private const string Untouched = "true true 420";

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

    /// <summary>The host has the opening written again; the DM writes until the source is done.</summary>
    private async Task<TaskCompletionSource> RewriteAsync(string text = "The tide turns, and with it the whole of the harbour, the mill and the road to the hills.")
    {
        var written = new TaskCompletionSource();
        _writing = written.Task;
        _next = Reply(text);
        (await _table.Regenerate(0)).EnsureSuccessStatusCode();
        await _table.WaitForPhaseAsync(1, "regenerating");
        return written;
    }

    private async Task FinishAsync(TaskCompletionSource written)
    {
        written.SetResult();
        await _table.WaitForPhaseAsync(1, "players");
    }

    private static string Sent(BrowserTab tab) => tab.Run("return requests.filter((r) => r.startsWith('PUT') && r.endsWith('/action')).length;");

    private static string SubmitIsOff(BrowserTab tab) => tab.Run($"return pressable('{Submit}')[0].attributes['aria-disabled'] ?? 'false';");

    private const string CtrlEnter = "box.dispatch('keydown', { key: 'Enter', ctrlKey: true });";

    // ---- The box stays where it is

    [Fact]
    public async Task An_edit_of_the_turn_above_does_not_move_the_box()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");

        (await _table.EditTurn(0, "The tide turns, and it takes the bridge, the boats and the lower road with it.")).EnsureSuccessStatusCode();
        Hear(tab);

        Assert.Contains("the lower road with it.", tab.Page);
        Assert.Equal(Untouched, Box(tab));
    }

    [Fact]
    public async Task A_turn_that_is_written_again_moves_the_box_at_no_moment_and_the_player_writes_on()
    {
        var tab = Write(Open(_table.Bob), "I bar the door");
        var written = await RewriteAsync();

        Hear(tab);
        Assert.Equal(Untouched, Box(tab));
        tab.Type(Action, "I bar the door and wait");
        // As in a browser the text is drawn with the next frame, not with the event.
        tab.Run("globalThis.frames = []; globalThis.requestAnimationFrame = (draw) => frames.push(draw);");
        foreach (var piece in new[] { "The tide turns, and with it ", "the whole of the harbour, " })
        {
            tab.Run($$"""streams.at(-1).handlers.dm_turn_delta({ data: JSON.stringify({ roundId: {{_app.Scalar("SELECT id FROM rounds WHERE number = 0")}}, round: 0, attempt: 2, text: '{{piece}}' }), lastEventId: '' }); for (const draw of frames.splice(0)) draw();""");
            Assert.Contains(piece.Trim(), tab.Page);
            Assert.Equal(Untouched, Box(tab));
        }

        tab.Run("globalThis.requestAnimationFrame = (draw) => { draw(); return 1; };");
        await FinishAsync(written);
        Hear(tab);

        Assert.Contains("the road to the hills.", tab.Page);
        Assert.Equal(Untouched, Box(tab));
        Assert.Equal("I bar the door and wait", tab.Value(Action));
        tab.Press(Submit);
        Assert.Equal("I bar the door and wait", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task Who_has_left_the_box_behind_to_read_further_up_is_not_moved_for_its_sake()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        // The text is on the screen, the box with the cursor below it.
        tab.Run("innerHeight = 200; scrollY += box.getBoundingClientRect().top - 300;");
        const string text = "return document.body.querySelector('.turn-body').getBoundingClientRect().top;";
        var at = tab.Run(text);

        (await _table.EditTurn(0, "The tide turns, and it takes the bridge, the boats and the lower road with it.")).EnsureSuccessStatusCode();
        Hear(tab);

        Assert.Contains("the lower road with it.", tab.Page);
        Assert.Equal(at, tab.Run(text));
    }

    [Fact]
    public async Task Somebody_who_joins_above_the_box_and_messages_above_the_chats_move_neither()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        var chat = Write(Open(_table.Bob), "Back in a minute", "text");
        var (carol, carolMe) = await _app.ActiveUser(_table.Admin, "carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), carolMe);
        await carol.CreateCharacterOk(_table.Id, CharacterApi.Mira("Ivo"));
        (await _table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/ooc", new { text = "Shall we wait for Ivo?" })).EnsureSuccessStatusCode();

        Hear(tab);
        Hear(chat);

        Assert.Contains("Ivo · carol", tab.Page.Replace("  ", " ", StringComparison.Ordinal));
        Assert.Contains("Shall we wait for Ivo?", chat.Page);
        Assert.Equal((Untouched, Untouched), (Box(tab), Box(chat)));
    }

    [Fact]
    public async Task The_hosts_editor_stays_where_it_is_when_something_changes_above_it()
    {
        var tab = Open(_table.Alice);
        tab.Press("Edit");
        Write(tab, "The tide turns at last.", "turn-edit-0");
        // Too many tabs, say: the page has a note at its top.
        tab.Run("const note = document.createElement('p'); const top = document.getElementById('app').childNodes[0]; globalThis.fetch = async () => ({ status: 429, ok: false, headers: { get: () => 'application/json' }, json: async () => ({ error: 'too_many_streams' }) }); EventSource.CONNECTING = 0; const s = streams.at(-1); s.readyState = 2; s.handlers.error();");

        Assert.Contains("open", tab.Page);
        Assert.Equal(Untouched, Box(tab));
    }

    // ---- While the DM writes the turn again, sending waits

    [Theory]
    [InlineData("press('Submit action');")]
    [InlineData(CtrlEnter)]
    [InlineData("formOf(box).dispatch('submit');")]
    public async Task Nothing_is_sent_while_the_turn_is_written_again(string sends)
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        Assert.Equal("false", SubmitIsOff(tab));
        var written = await RewriteAsync();
        Hear(tab);

        Assert.Contains(Waits, tab.Page);
        Assert.Equal("true", SubmitIsOff(tab));
        tab.Run(sends);
        Assert.Equal(("0", "I bar the door."), (Sent(tab), tab.Value(Action)));

        await FinishAsync(written);
        Hear(tab);

        Assert.DoesNotContain(Waits, tab.Page);
        Assert.Equal("false", SubmitIsOff(tab));
        tab.Run(sends);
        Assert.Equal("1", Sent(tab));
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task A_page_that_has_not_heard_of_the_rewriting_keeps_the_text_the_server_refuses()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        var written = await RewriteAsync();

        tab.Press(Submit);

        Assert.Equal("1", Sent(tab));
        Assert.Contains("The DM is rewriting the last turn.", tab.Page);
        Assert.Equal("I bar the door.", tab.Value(Action));
        Assert.Equal("true true", tab.Run("return [document.activeElement === box, shown(box)].join(' ');"));
        await FinishAsync(written);
        Hear(tab);
        tab.Press(Submit);
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task A_reload_in_the_middle_brings_the_text_back_for_the_same_round()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        var written = await RewriteAsync();
        Hear(tab);

        var again = Write(Open(_table.Bob, tab.SessionStorage), "I bar the door twice.");
        Assert.Contains(Waits, again.Page);
        Assert.Equal("true", SubmitIsOff(again));
        await FinishAsync(written);
        Hear(again);

        // Not a word of another round, and no question before it is sent.
        Assert.DoesNotContain("You wrote this text for round", again.Page);
        again.Press(Submit);
        Assert.Equal("I bar the door twice.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task When_the_rewriting_fails_the_same_text_can_be_sent_for_the_turn_there_was()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        var written = await RewriteAsync();
        _next = context => { context.Response.StatusCode = (int)HttpStatusCode.Unauthorized; return Task.CompletedTask; };
        Hear(tab);
        tab.Heard();
        await FinishAsync(written);
        Hear(tab);

        Assert.Equal(Untouched, Box(tab));
        Assert.DoesNotContain(Rewritten, tab.Page);
        Assert.EndsWith($"so this version stays. | {Again}", tab.Heard(), StringComparison.Ordinal);
        tab.Press(Submit);
        Assert.Equal("I bar the door.", (await _table.Round(_table.Bob)).MyAction!.Text);
    }

    [Fact]
    public async Task A_screen_reader_hears_once_that_sending_waits_and_once_that_it_goes_again()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        const string status = "return document.body.querySelector('.phase-status');";
        // The panel's status line is read out when it changes, also when it is given the same words again.
        tab.Run($"globalThis.status = (() => {{ {status} }})(); globalThis.told = []; const set = Object.getOwnPropertyDescriptor(Node.prototype, 'textContent'); Object.defineProperty(status, 'textContent', {{ get() {{ return set.get.call(this); }}, set(value) {{ told.push(value); set.set.call(this, value); }} }});");
        var written = await RewriteAsync();
        Hear(tab);
        tab.Type(Action, "I bar the door a").Type(Action, "I bar the door an");
        ShowTheRoundAgain(100_001);

        Assert.Equal("The DM is rewriting the last turn at the host's request. Actions wait until it is done.", tab.Run("return told.join(' | ');"));
        Assert.Equal("", tab.Heard());

        await FinishAsync(written);
        Hear(tab);
        tab.Type(Action, "I bar the door and").Type(Action, "I bar the door and wait");
        ShowTheRoundAgain(100_002);
        ShowTheRoundAgain(100_003);

        Assert.Equal($"{Again} {Rewritten}", tab.Heard());
        Assert.Equal("2", tab.Run("return told.length;"));

        // Something else in the round changes, and the page asks for it anew.
        void ShowTheRoundAgain(long id) => tab.Receive([("turn_deadline", """{"seconds":3600,"at":"2026-12-01T00:00:00Z"}""", id)]);
    }

    // ---- The turn they answer is another one by now

    [Fact]
    public async Task Who_looks_only_at_the_box_learns_there_that_the_turn_has_changed()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        (await _table.EditTurn(0, "The tide turns, and it takes the bridge.")).EnsureSuccessStatusCode();

        Hear(tab);

        Assert.Contains(Rewritten, tab.Run("return visible(formOf(box));"));
        Assert.Equal(Rewritten, tab.Heard());
        Assert.Equal(Untouched, Box(tab));
        tab.Press(Submit);
        Assert.DoesNotContain(Rewritten, tab.Page);
    }

    [Fact]
    public async Task Without_a_word_written_there_is_nothing_to_say_at_the_box()
    {
        var tab = Open(_table.Bob);
        var written = await RewriteAsync();
        Hear(tab);
        await FinishAsync(written);

        Hear(tab);

        Assert.DoesNotContain(Rewritten, tab.Page);
        Assert.DoesNotContain(Again, tab.Heard());
    }

    [Fact]
    public async Task The_host_who_edits_the_turn_and_plays_is_not_told_of_their_own_edit()
    {
        var tab = Write(Open(_table.Alice), "Corin waits.");
        tab.Press("Edit").Type("turn-edit-0", "The tide turns, and it takes the bridge.").Press("Save turn");

        Hear(tab);

        Assert.Contains("it takes the bridge.", tab.Page);
        Assert.DoesNotContain(Rewritten, tab.Page);
    }

    [Fact]
    public async Task In_a_pause_and_while_the_dm_writes_the_round_the_box_goes_as_before()
    {
        var tab = Write(Open(_table.Bob), "I bar the door.");
        var written = await RewriteAsync();
        (await _table.Lifecycle("pause")).EnsureSuccessStatusCode();

        Hear(tab);

        Assert.Equal("false", tab.Run("return shown(box);"));
        Assert.Contains("Your unsent text is kept.", tab.Page);
        Assert.Equal("h2: Round 1", tab.Focused);
        written.SetResult();
    }
}
