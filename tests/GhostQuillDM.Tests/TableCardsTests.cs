using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// The tables of the admin pages (#129, spec §8): one markup, which the stylesheet shows as a table on a wide screen and as a card per row on a narrow
/// one. The real web UI in a <see cref="BrowserTab"/> against the real server; what only a layout can show is read from <c>app.css</c>.
/// </summary>
public sealed partial class TableCardsTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private HttpClient _admin = null!;
    private Dictionary<string, string> _texts = null!;

    public void Dispose()
    {
        _tabs.ForEach(tab => tab.Dispose());
        _app.Dispose();
    }

    /// <summary>An admin, a user, a provider and an adventure with a job that was given up, all with rows of their own.</summary>
    private async Task Fill(string language)
    {
        (_admin, _) = await _app.Admin();
        (await _admin.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        _texts = (await _admin.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;
        await _app.ActiveUser(_admin, "mira");
        (await _admin.PostAsJsonAsync("/api/admin/providers",
            new { name = "local", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "fake-7b", contextSize = 16384, maxParallel = 1 })).EnsureSuccessStatusCode();
        var adventure = await _admin.CreateAdventureOk();
        _app.Execute(
            """
            INSERT INTO rounds (adventure_id, number, created_at) VALUES ($id, 1, '2026-12-01T00:00:00Z');
            INSERT INTO dm_turns (round_id, attempt, status, text, created_at) VALUES (last_insert_rowid(), 1, 'done', 'Round one.', '2026-12-01T00:00:00Z');
            UPDATE rounds SET final_dm_turn_id = (SELECT id FROM dm_turns WHERE round_id = rounds.id), final_at = created_at WHERE adventure_id = $id;
            INSERT INTO turn_final_jobs (adventure_id, round_id, round, hook, state, attempts, last_error, created_at, finished_at)
            SELECT adventure_id, id, number, 'archivist', 'failed', 8, 'connection_failed', created_at, created_at FROM rounds WHERE adventure_id = $id;
            """, adventure.Id);
        _app.Execute(
            """
            INSERT INTO call_log (at, provider_id, provider_name, purpose, requested_model, messages, prompt_tokens, completion_tokens, latency_ms, outcome)
            SELECT strftime('%Y-%m-%dT%H:%M:%f0000Z', 'now'), id, name, 'provider_test', 'fake-7b', '[]', 7, 3, 1, 'ok' FROM providers WHERE id > $id
            """, 0);
    }

    /// <summary>The page on a screen as narrow as a phone's.</summary>
    private BrowserTab Open(string page)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_admin), page, before: "globalThis.narrow = true;");
        _tabs.Add(tab);
        return tab;
    }

    private string Text(string key) => _texts.GetValueOrDefault(key, key).Replace("{count}", "1", StringComparison.Ordinal);

    private sealed record Row(string Name, List<string> Labels, List<string> Cells, List<string> Actions);
    private sealed record TableText(List<string> Columns, List<Row> Rows, string Wrong);

    /// <summary>The page's tables as a screen reader finds them, by their roles; <c>Wrong</c> is what has no role, or not the one of its element.</summary>
    private static List<TableText> Tables(BrowserTab tab) => JsonSerializer.Deserialize<List<TableText>>(tab.Run("""
        const roles = { table: ['table'], thead: ['rowgroup'], tbody: ['rowgroup'], tr: ['row'], th: ['columnheader', 'rowheader'], td: ['cell'] };
        const text = (n) => visible(n).replace(/\s+/g, ' ').trim();
        const by = (node, role) => [...node.querySelectorAll(`[role="${role}"]`)];
        return JSON.stringify([...document.getElementById('app').querySelectorAll('table')].map((table) => {
          const wrong = [table, ...Object.keys(roles).flatMap((tag) => [...table.querySelectorAll(tag)])]
            .filter((n) => !roles[n.tag].includes(n.attributes.role)).map((n) => n.tag).join(' ');
          return {
            columns: by(table, 'columnheader').map(text),
            wrong,
            rows: by(table, 'row').filter((r) => !by(r, 'columnheader').length).map((row) => {
              const cells = row.childNodes;
              return {
                name: by(row, 'rowheader').map(text).join('|'),
                labels: cells.map((c) => c.attributes['data-label'] ?? ''),
                cells: cells.map(text),
                actions: [...row.querySelectorAll('a, button, summary')].filter(usable).map((n) => n.textContent),
              };
            }),
          };
        }));
        """), JsonSerializerOptions.Web)!;

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task Every_table_names_its_columns_and_rows_and_every_value_carries_its_columns_name(string language)
    {
        await Fill(language);

        foreach (var (page, count, name) in new[] { ("users", 1, "admin"), ("providers", 2, "local"), ("adventures", 1, "The Sunken Crown"), ("system", 1, "") })
        {
            var tables = Tables(Open($"#/admin/{page}"));

            Assert.Equal(count, tables.Count);
            foreach (var table in tables)
            {
                Assert.Equal("", table.Wrong);
                Assert.NotEmpty(table.Rows);
                Assert.All(table.Rows, row =>
                {
                    Assert.NotEmpty(row.Name);
                    Assert.Equal(row.Name, row.Cells[0]);
                    Assert.Equal(table.Columns, row.Labels);
                });
                Assert.Contains(table.Rows, row => row.Name.StartsWith(name, StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task Every_action_of_a_row_is_a_button_or_link_that_the_keyboard_reaches(string language)
    {
        await Fill(language);
        string[] adventure = ["adventures.failedJobs", "0", "calls.open", "memory.open", "export.storyShort", "export.dataShort", "memory.rebuild", "common.delete"];

        foreach (var (page, name, actions) in new (string Page, string Name, string[] Actions)[]
        {
            ("users", "mira", ["users.lock", "users.makeAdmin", "users.resetPassword", "common.delete"]),
            ("providers", "local", ["providers.test", "common.edit", "common.delete"]),
            ("adventures", "The Sunken Crown", adventure),
        })
        {
            var tab = Open($"#/admin/{page}");

            var row = Tables(tab)[0].Rows.Single(row => row.Name.StartsWith(name, StringComparison.Ordinal));
            Assert.Equal(actions.Select(Text).Order(StringComparer.Ordinal), row.Actions.Order(StringComparer.Ordinal));
            foreach (var action in row.Actions)
            {
                Assert.Equal(action, tab.Run($$"""
                    const all = [...document.querySelector('.table').querySelectorAll('a, button, summary')];
                    all.find((n) => n.textContent === {{JsonSerializer.Serialize(action)}}).focus();
                    return document.activeElement?.textContent;
                    """));
            }
            Assert.Equal("0", tab.Run("return document.getElementById('app').querySelectorAll('[tabindex]').length;"));
        }
    }

    [Fact]
    public async Task An_action_of_a_row_does_what_it_did()
    {
        await Fill("en");
        var tab = Open("#/admin/users");

        tab.Press(_texts["users.lock"]);

        var mira = Tables(tab)[0].Rows.Single(row => row.Name == "mira");
        Assert.Equal(_texts["users.status.locked"], mira.Cells[2]);
        Assert.Contains(_texts["users.unlock"], mira.Actions);
    }

    // ---- After an action the user is still at the row

    private static string At(BrowserTab tab) => tab.Run("""
        let row = document.activeElement;
        while (row && row.tag !== 'tr') row = row.parentNode;
        return `${row ? visible(row.querySelector('th')).replace(/\s+/g, ' ').trim() : ''} > ${document.activeElement?.textContent.trim()}`;
        """);

    private static string Said(BrowserTab tab) => tab.Run("return document.querySelector('.answer').textContent;");

    /// <summary>How often a screen reader is told this.</summary>
    private static int Announced(BrowserTab tab, string text) =>
        int.Parse(tab.Run($"return document.getElementById('announcer').childNodes.filter((n) => n.textContent === {JsonSerializer.Serialize(text)}).length;"));

    private static BrowserTab Act(BrowserTab tab, string label, int index = 0)
    {
        tab.Run($"pressable({JsonSerializer.Serialize(label)})[{index}].focus();");
        return tab.Press(label, index);
    }

    [Fact]
    public async Task The_focus_stays_in_the_row_whose_button_was_pressed()
    {
        await Fill("en");
        await _app.ActiveUser(_admin, "noor");
        var tab = Open("#/admin/users");

        Act(tab, "Lock", 1);
        Assert.Equal("noor > Unlock", At(tab));
        Act(tab, "Unlock");
        Assert.Equal("noor > Lock", At(tab));
        Act(tab, "Make admin", 1);
        Assert.Equal("noor > Remove admin", At(tab));

        // Its row goes: the one that takes its place, by its name; a key that is still held presses nothing there.
        Act(tab, "Delete").Press("Really delete?");
        Assert.Equal("noor > noor", At(tab));
        Act(tab, "Delete").Press("Really delete?");
        Assert.Equal("admin (you) > admin (you)", At(tab));
    }

    [Theory]
    [InlineData("providers", "h1: LLM providers")]
    [InlineData("adventures", "h1: All adventures")]
    public async Task With_the_last_row_the_focus_goes_to_the_heading(string page, string heading)
    {
        await Fill("en");
        var tab = Open($"#/admin/{page}");

        Act(tab, "Delete").Press("Really delete?");

        Assert.DoesNotContain(Tables(tab), table => table.Rows.Any(row => row.Actions.Contains("Delete")));
        Assert.Equal(heading, tab.Focused);
    }

    [Fact]
    public async Task The_focus_of_a_user_who_has_gone_on_is_left_alone_and_a_table_scrolled_sideways_stays_so()
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        tab.Run("document.querySelector('.table-wrap').scrollLeft = 80; hold = 'GET /api/admin/users';");
        Act(tab, "Lock");
        tab.Run("pressable('Server settings')[0].focus(); release();");

        Assert.Equal("a: Server settings", tab.Focused);
        Assert.Equal("80", tab.Run("return document.querySelector('.table-wrap').scrollLeft;"));
    }

    [Theory]
    [InlineData("users", "users.lock", "", "POST")]
    [InlineData("providers", "common.delete", "common.confirmDelete", "DELETE")]
    [InlineData("adventures", "common.delete", "common.confirmDelete", "DELETE")]
    [InlineData("adventures", "memory.rebuild", "memory.rebuildConfirm", "POST")]
    [InlineData("adventures", "export.storyShort", "", "GET")]
    public async Task What_went_wrong_stands_in_the_bar_on_the_screen(string page, string action, string sure, string method)
    {
        await Fill("de");
        var tab = Open($"#/admin/{page}");
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => ((init?.method ?? 'GET') === '{method}' ? Promise.reject(new TypeError()) : real(url, init));");

        Act(tab, _texts[action]);
        if (sure.Length > 0) tab.Press(_texts[sure]);

        Assert.Equal(_texts["error.network"], Said(tab));
        Assert.Equal("1", tab.Run("return [...document.getElementById('app').querySelectorAll('.msg-error')].length;"));
        Assert.StartsWith(page switch { "users" => "mira", "providers" => "local", _ => "The Sunken Crown" }, At(tab), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_rebuild_of_the_memory_says_in_the_bar_that_it_has_begun(string language)
    {
        await Fill(language);
        var tab = Open("#/admin/adventures");

        Act(tab, _texts["memory.rebuild"]).Press(_texts["memory.rebuildConfirm"]);

        var said = Said(tab);
        Assert.StartsWith(_texts["memory.rebuiltFrom"].Split('{')[0], said, StringComparison.Ordinal);
        Assert.Equal(1, Announced(tab, said));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_temporary_password_stands_in_its_users_row_until_it_is_closed(string language)
    {
        await Fill(language);
        await _app.ActiveUser(_admin, "noor");
        var tab = Open("#/admin/users");
        string Note(string of) => tab.Run($$"""
            const row = [...document.querySelector('.table').querySelectorAll('tr')].find((r) => r.querySelector('th').textContent === '{{of}}');
            return row.querySelector('.row-note')?.querySelector('p').textContent ?? '';
            """);
        tab.Run("globalThis.seen = []; Object.getPrototypeOf(document.body).scrollIntoView = function (how) { seen.push(`${this.className} ${how.block}`); };");

        Act(tab, _texts["users.resetPassword"]);

        var note = Note("mira");
        var password = Regex.Match(note, "(?<=mira: )\\S+").Value;
        Assert.Equal(_texts["users.tempPassword"].Replace("{name}", "mira").Replace("{password}", password), note);
        Assert.Equal(1, Announced(tab, note));
        Assert.Equal("row-note nearest", tab.Run("return seen.join();"));
        Assert.Equal($"mira > {_texts["users.resetPassword"]}", At(tab));
        Assert.True((await _app.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "mira", password })).IsSuccessStatusCode);

        // Whatever else is done, also when that fails, and in another language.
        Act(tab, _texts["users.resetPassword"], 1);
        Act(tab, _texts["users.lock"]).PassWhile().PassSeconds();
        tab.Run("offline = true;");
        Act(tab, _texts["users.unlock"]);
        tab.Run("offline = false; fire('keydown', { key: 'Escape' });");
        Assert.Equal(note, Note("mira"));
        Assert.Contains("noor", Note("noor"));
        tab.Run($"const lang = document.getElementById('lang'); lang.value = '{(language == "en" ? "de" : "en")}'; lang.dispatch('change');");
        Assert.Contains(password, Note("mira"));
        tab.Run($"const lang = document.getElementById('lang'); lang.value = '{language}'; lang.dispatch('change');");
        Assert.Equal(note, Note("mira"));

        // It is nowhere but on the page.
        Assert.DoesNotContain(password, string.Join('\n', tab.SessionStorage.Concat(tab.Browser.LocalStorage).Select(kept => kept.Value)));
        Assert.Equal("1", tab.Run($$"""
            const all = (n) => [n, ...(n.childNodes ?? []).flatMap(all)];
            return all(document.body).filter((n) => n.data?.includes('{{password}}')).length;
            """));

        Act(tab, _texts["common.close"]);
        Assert.Equal("", Note("mira"));
        Assert.Contains("noor", Note("noor"));
        Assert.Equal("mira > mira", At(tab));

        tab.Hash = "#/account";
        tab.Hash = "#/admin/users";
        Assert.Equal("", Note("noor"));
    }

    /// <summary>How often the temporary password for mira is anywhere on the page, and in the line for screen readers.</summary>
    private string Passwords(BrowserTab tab) => tab.Run($$"""
        const text = {{JsonSerializer.Serialize(_texts["users.tempPassword"].Split("{password}")[0].Replace("{name}", "mira", StringComparison.Ordinal))}};
        const all = (n) => [n, ...(n.childNodes ?? []).flatMap(all)];
        const count = (id) => all(document.getElementById(id)).filter((n) => n.data?.includes(text)).length;
        return `${count('app')} shown, ${count('announcer')} announced`;
        """);

    [Theory]
    [InlineData("location.hash = '#/account'; fire('hashchange');")]
    [InlineData("press('Menu'); press('Sign out');")]
    public async Task A_temporary_password_goes_with_the_page_for_screen_readers_too(string leave)
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        Act(tab, "Reset password");
        Assert.Equal("1 shown, 1 announced", Passwords(tab));

        tab.Run(leave);

        Assert.Equal("0 shown, 0 announced", Passwords(tab));
    }

    /// <summary>Resets the password of mira; the server's answer comes only at release().</summary>
    private static async Task ResetLate(BrowserTab tab, HttpClient admin)
    {
        var mira = (await admin.GetFromJsonAsync<List<Me>>("/api/admin/users"))!.Single(user => user.Username == "mira");
        tab.Run($"hold = 'POST /api/admin/users/{mira.Id}/reset-password';");
        Act(tab, "Reset password");
    }

    /// <summary>A script: the page that is loading gets its answers only at go(); go(1) answers all but the first question since.</summary>
    private const string Stuck = """
        const real = fetch;
        const waiting = [];
        globalThis.fetch = (url, init) => ((init?.method ?? 'GET') === 'GET' && url.startsWith('/api/') ? new Promise((resolve) => { waiting.push(() => resolve(real(url, init))); }) : real(url, init));
        globalThis.go = (from = 0) => { if (from === 0) globalThis.fetch = real; for (const next of waiting.splice(from)) next(); };
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the next page is still loading when the answer comes
    public async Task A_temporary_password_that_comes_after_the_page_was_left_is_neither_shown_nor_announced(bool loading)
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        await ResetLate(tab, _admin);

        if (loading) tab.Run(Stuck);
        tab.Hash = "#/admin/settings";
        tab.Run("release();");
        if (loading)
        {
            // The page that was left is still on the screen, and gets its list.
            tab.Run("go(1);");
            Assert.Equal("h1: Users", tab.Run("const { tag, textContent } = document.getElementById('app').querySelector('h1'); return `${tag}: ${textContent}`;"));
            Assert.Equal("0 shown, 0 announced", Passwords(tab));
            tab.Run("go();");
        }

        Assert.Equal("h1: Server settings", tab.Focused);
        Assert.Equal("0 shown, 0 announced", Passwords(tab));
        tab.Hash = "#/admin/users";
        Assert.Equal("0 shown, 0 announced", Passwords(tab));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the page is still loading in the other language when the answer comes
    public async Task A_temporary_password_that_comes_after_a_change_of_the_language_is_shown_and_announced_once(bool loading)
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        await ResetLate(tab, _admin);

        if (loading) tab.Run(Stuck);
        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        tab.Run("release();");
        if (loading) tab.Run("go();");

        _texts = (await _admin.GetFromJsonAsync<Dictionary<string, string>>("/i18n/de.json"))!;
        Assert.Equal("1 shown, 1 announced", Passwords(tab));
        Act(tab, _texts["common.close"]);
        Assert.StartsWith("0 shown", Passwords(tab), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Of_two_resets_only_the_password_that_counts_is_told()
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        // Pressed twice before the server has answered: that is one reset.
        await ResetLate(tab, _admin);
        tab.Run("requests.length = 0;");
        Act(tab, "Reset password").Run("release();");
        Assert.DoesNotContain("reset-password", tab.Run("return requests.join();"), StringComparison.Ordinal);
        Assert.Equal("1 shown, 1 announced", Passwords(tab));

        // And once more: the one before is no longer valid.
        Act(tab, "Reset password");
        Assert.Equal("1 shown, 1 announced", Passwords(tab));
        Assert.Equal("true", tab.Run("return document.getElementById('app').textContent.includes(document.getElementById('announcer').textContent);"));
    }

    [Fact]
    public async Task A_temporary_password_is_shown_even_if_the_list_cannot_be_loaded_again()
    {
        await Fill("en");
        var tab = Open("#/admin/users");
        tab.Run("const real = fetch; globalThis.fetch = (url, init) => ((init?.method ?? 'GET') === 'GET' ? Promise.reject(new TypeError()) : real(url, init));");

        Act(tab, "Reset password");

        Assert.Contains("Temporary password for mira: ", tab.Page);
        Assert.Equal(_texts["error.network"], Said(tab));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_tests_of_a_provider_come_into_view_with_the_focus_on_their_heading(string language)
    {
        await Fill(language);
        var tab = Open("#/admin/providers");
        tab.Run("globalThis.seen = []; Object.getPrototypeOf(document.body).scrollIntoView = function (how) { seen.push(`${this.querySelector('h2').textContent} ${how.block}`); };");

        Act(tab, _texts["providers.test"]);

        var title = _texts["providers.testTitle"].Replace("{name}", "local");
        Assert.Equal($"h2: {title}", tab.Focused);
        Assert.Equal($"{title} start", tab.Run("return seen.join();"));
    }

    // ---- What makes a card of a row

    [Fact]
    public void On_a_narrow_screen_a_card_shows_each_value_with_its_name_and_buttons_large_enough_to_tap()
    {
        NarrowStyles.AssertHas(".table tbody :is(th, td)::before", "content: attr(data-label)");
        NarrowStyles.AssertHas(".table .btn, .table .badge-button", "min-height: 2.75rem");
        // Nothing to scroll sideways, and nothing hidden but the name of the column with the buttons, and their box where a row has none. The headings are out of sight, not gone.
        NarrowStyles.AssertHas(".table-wrap", "overflow-x: visible");
        NarrowStyles.AssertHas("main", "overflow-wrap: anywhere");
        NarrowStyles.AssertHas(".table tbody :is(th, td)", "overflow-wrap: anywhere");
        Assert.Equal([".table tbody .table-actions::before, .table tbody .table-actions:has(.cell:empty)"],
            NarrowStyles.Rules().Where(r => r.Selector.Contains(".table", StringComparison.Ordinal) && Hidden().IsMatch(r.Body)).Select(r => r.Selector));
    }

    [Fact]
    public void On_a_wide_screen_a_table_scrolls_in_its_own_box_and_not_with_the_page()
    {
        NarrowStyles.AssertHasEverywhere(".table-wrap { overflow-x: auto; }");
        // Whatever stands between it and the page may be narrower than the table.
        NarrowStyles.AssertHasEverywhere(".stack > * { min-width: 0; }");
    }

    [Fact]
    public async Task A_button_that_asks_again_has_the_room_for_its_question_from_the_start()
    {
        await Fill("de");
        var tab = Open("#/admin/adventures");

        // The one that deletes, the one that rebuilds the memory, and the one that skips the job given up.
        Assert.Equal(string.Join('|', new[] { "memory.rebuildConfirm", "common.confirmDelete", "jobs.skipConfirm" }.Select(key => _texts[key])),
            tab.Run("return [...document.getElementById('app').querySelectorAll('button')].filter((b) => b.attributes['data-confirm']).map((b) => b.attributes['data-confirm']).join('|');"));
        NarrowStyles.AssertHas(".btn[data-confirm]", "display: inline-grid");
        NarrowStyles.AssertHas(".btn[data-confirm]::after", "content: attr(data-confirm)");
    }

    [GeneratedRegex("display: none|visibility: hidden")]
    private static partial Regex Hidden();

    [Fact]
    public void Every_table_of_the_app_is_made_the_same_way() =>
        Assert.Equal(["table.js"], Directory.EnumerateFiles(Path.Join(BrowserModules.WwwRoot(), "js"), "*.js", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("el('table'", StringComparison.Ordinal)).Select(Path.GetFileName));
}
