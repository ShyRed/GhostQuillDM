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

    /// <summary>An admin, a player, a provider and an adventure, all with rows of their own.</summary>
    private async Task Fill(string language)
    {
        (_admin, _) = await _app.Admin();
        (await _admin.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        _texts = (await _admin.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;
        await _app.ActiveUser(_admin, "mira");
        (await _admin.PostAsJsonAsync("/api/admin/providers",
            new { name = "local", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "fake-7b", contextSize = 16384, maxParallel = 1 })).EnsureSuccessStatusCode();
        await _admin.CreateAdventureOk();
        _app.Execute(
            """
            INSERT INTO call_log (at, provider_id, provider_name, purpose, requested_model, messages, prompt_tokens, completion_tokens, latency_ms, outcome)
            SELECT strftime('%Y-%m-%dT%H:%M:%f0000Z', 'now'), id, name, 'provider_test', 'fake-7b', '[]', 7, 3, 1, 'ok' FROM providers WHERE id > $id
            """, 0);
    }

    private BrowserTab Open(string page)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_admin), page);
        _tabs.Add(tab);
        return tab;
    }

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
                actions: [...row.querySelectorAll('button'), ...row.querySelectorAll('a')].filter(usable).map((n) => n.textContent),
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
        string[] adventure = ["calls.open", "memory.open", "export.storyShort", "export.dataShort", "memory.rebuild", "common.delete"];

        foreach (var (page, name, actions) in new[]
        {
            ("users", "mira", (string[])["users.lock", "users.makeAdmin", "users.resetPassword", "common.delete"]),
            ("providers", "local", ["providers.test", "common.edit", "common.delete"]),
            ("adventures", "The Sunken Crown", adventure),
        })
        {
            var tab = Open($"#/admin/{page}");

            var row = Tables(tab)[0].Rows.Single(row => row.Name.StartsWith(name, StringComparison.Ordinal));
            Assert.Equal(actions.Select(key => _texts[key]).Order(StringComparer.Ordinal), row.Actions.Order(StringComparer.Ordinal));
            foreach (var action in row.Actions)
            {
                Assert.EndsWith($": {action}", tab.Run($"pressable({JsonSerializer.Serialize(action)})[0].focus(); return `: ${{document.activeElement?.textContent}}`;"));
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

    // ---- What makes a card of a row

    private static readonly string Css = Comment().Replace(File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "css", "app.css")), "");

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    /// <summary>The rules for a narrow screen, by selector.</summary>
    private static List<(string Selector, string Body)> NarrowRules() =>
        [.. NarrowBlock().Matches(Css).SelectMany(block => Rule().Matches(block.Groups[1].Value)).Select(m => (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()))];

    // A phone in landscape is up to 956 px wide, and a screen of 3840 px has 960 of them at 400 %.
    [GeneratedRegex(@"@media \(max-width: 960px\) \{((?:[^{}]*\{[^{}]*\})*)\s*\}")]
    private static partial Regex NarrowBlock();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}")]
    private static partial Regex Rule();

    [Fact]
    public void On_a_narrow_screen_a_card_shows_each_value_with_its_name_and_buttons_large_enough_to_tap()
    {
        var rules = NarrowRules();

        Assert.Contains(rules, r => r.Selector == ".table tbody :is(th, td)::before" && r.Body.Contains("content: attr(data-label)", StringComparison.Ordinal));
        Assert.Contains(rules, r => r.Selector == ".table .btn, .table .badge-button" && r.Body.Contains("min-height: 2.75rem", StringComparison.Ordinal));
        // Nothing to scroll sideways, and nothing hidden but the box for buttons where a row has none. The headings are out of sight, not gone.
        Assert.Contains(rules, r => r.Selector == ".table-wrap" && r.Body.Contains("overflow-x: visible", StringComparison.Ordinal));
        Assert.Equal([".table tbody .table-actions::before, .table tbody .table-actions:has(.cell:empty)"],
            rules.Where(r => r.Selector.Contains(".table", StringComparison.Ordinal) && Hidden().IsMatch(r.Body)).Select(r => r.Selector));
    }

    [GeneratedRegex("display: none|visibility: hidden")]
    private static partial Regex Hidden();

    [Fact]
    public void Every_table_of_the_app_is_made_the_same_way() =>
        Assert.Equal(["table.js"], Directory.EnumerateFiles(Path.Join(BrowserModules.WwwRoot(), "js"), "*.js", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("el('table'", StringComparison.Ordinal)).Select(Path.GetFileName));
}
