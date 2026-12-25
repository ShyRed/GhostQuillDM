using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// Exporting in the browser (#26): the host's export card on the adventure page, first and with the story as the primary download once the adventure
/// is finished, lower down before, with what each file holds; and the admins' export links in the list of every adventure. In German and English.
/// Runs the real ES modules in Jint with canned API replies, as <see cref="AdminToolingUiTests"/> does.
/// </summary>
public sealed class ExportUiTests
{
    private const string Browser =
        """
        globalThis.Intl = {
          NumberFormat: class { constructor(locale) { this.locale = locale; } format(n) { return `[${this.locale}:${n}]`; } },
          DateTimeFormat: class { constructor(locale) { this.locale = locale; } format(d) { return `[${this.locale}-date:${d.toISOString().slice(0, 16)}]`; } },
        };
        globalThis.document.documentElement = {};
        globalThis.setTimeout = () => 0;
        globalThis.clearTimeout = () => {};
        globalThis.setInterval = () => 0;
        globalThis.navigator = { language: 'en' };
        globalThis.location = { origin: 'https://play.example', pathname: '/', hash: '' };
        globalThis.clearInterval = () => {};
        const proto = Object.getPrototypeOf(document.createElement('x'));
        proto.addEventListener = () => {};
        Object.defineProperty(proto, 'dataset', { get() { return this.data ??= {}; } });
        globalThis.fetch = async (url) => {
          if (url.startsWith('i18n/')) return { ok: true, json: async () => JSON.parse(dictionaries[url.includes('/de.') ? 'de' : 'en']) };
          const reply = replies[url] ?? '500';
          const [status, body] = [Number(reply.slice(0, 3)), reply.slice(4)];
          return { status, ok: status < 400, headers: { get: () => (body ? 'application/json' : 'text/plain') }, json: async () => JSON.parse(body), blob: async () => body };
        };
        """;

    private static string Run(string language, string script, Dictionary<string, string>? replies = null)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("dictionaries", new Dictionary<string, string>
        {
            ["de"] = File.ReadAllText(Path.Join(i18n, "de.json")),
            ["en"] = File.ReadAllText(Path.Join(i18n, "en.json")),
        });
        engine.SetValue("replies", replies ?? []);
        engine.Execute(Browser);
        engine.SetValue("lang", language);
        engine.Modules.Add("harness",
            $$"""
            import { setLanguage } from './js/i18n.js';
            import { adminAdventuresView, adventureView, exportPanel, saveExport } from './js/views/adventures.js';
            import { el } from './js/dom.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    [Theory]
    [InlineData("en", "Export", "This adventure is finished. Take its story with you", "Download the story so far", "Story (Markdown)", "All data (JSON)",
        "the campaign bible and every DM-only secret")]
    [InlineData("de", "Exportieren", "Dieses Abenteuer ist beendet. Nimm seine Geschichte mit", "Lade die bisherige Geschichte", "Geschichte (Markdown)",
        "Alle Daten (JSON)", "die Kampagnenbibel und alle Geheimnisse des DM")]
    public void The_host_downloads_the_story_and_the_data_prominently_once_the_adventure_is_finished(string language, string title, string finishedIntro,
        string activeIntro, string story, string data, string secrets)
    {
        var html = Run(language, """
            return [exportPanel({ id: 7, state: 'finished' }).html(), exportPanel({ id: 7, state: 'active' }).html()].join('\n---\n');
            """);

        var (finished, active) = (html.Split("\n---\n")[0], html.Split("\n---\n")[1]);
        Assert.Contains($"<h2>{title}</h2>", finished);
        // Finished: the card stands out and the story is the primary download.
        Assert.Contains("class=\"card export-panel export-finished\"", finished);
        Assert.Contains(finishedIntro, finished);
        Assert.Contains($"<a class=\"btn btn-primary\" href=\"/api/adventures/7/export/markdown\" download=\"\">{story}</a>", finished);
        Assert.Contains($"<a class=\"btn\" href=\"/api/adventures/7/export/json\" download=\"\">{data}</a>", finished);
        Assert.Contains(secrets, finished);
        // Before: a plain card, both downloads alike.
        Assert.Contains("class=\"card export-panel\"", active);
        Assert.DoesNotContain("export-finished", active);
        Assert.Contains(activeIntro, active);
        Assert.Contains($"<a class=\"btn\" href=\"/api/adventures/7/export/markdown\" download=\"\">{story}</a>", active);
        Assert.Contains($"<a class=\"btn\" href=\"/api/adventures/7/export/json\" download=\"\">{data}</a>", active);
        Assert.Contains(secrets, active);
    }

    /// <summary>The canned replies of the adventure page of adventure 7 in <paramref name="state"/>, seen by a user in <paramref name="role"/>.</summary>
    private static Dictionary<string, string> AdventurePage(string state, string role) => new()
    {
        ["/api/adventures/7"] = "200 " + Json(new
        {
            id = 7, title = "The Sunken Crown", state, language = "en", role, host = new { id = 1, username = "alice" }, premise = "", genre = "", tone = "",
            lines = "", veils = "", providerId = 1, deathMode = "heroic", attributes = new[] { "Agility" }, attributeMin = -2, attributeMax = 3, maxPlayers = 4,
            maxHp = 10, inviteCode = role == "host" ? "ABCD2345" : null, players = new[] { new { id = 2, username = "bob" } },
            joinRequests = Array.Empty<object>(), maxPlayersLimit = 6,
        }),
        ["/api/adventures/providers"] = "200 " + Json(new[] { new { id = 1, name = "fake" } }),
        ["/api/adventures/7/characters"] = "200 []",
        ["/api/adventures/7/round"] = "200 " + Json(new
        {
            round = 1, phase = state == "finished" ? "finished" : "players", characters = Array.Empty<object>(), actionMaxLength = 20000,
        }),
    };

    [Theory]
    [InlineData("en", "Export")]
    [InlineData("de", "Exportieren")]
    public void The_adventure_page_shows_the_export_first_once_finished_lower_down_before_and_never_to_a_player(string language, string title)
    {
        string Page(string state, string role) => Run(language, "return (await adventureView({ me: { id: 1, username: 'alice' } }, 7)).html();",
            AdventurePage(state, role));

        var finished = Page("finished", "host");
        var active = Page("active", "host");

        // Finished: the export is the first card, before the host controls, and it stands out.
        Assert.Contains($"<h2>{title}</h2>", finished);
        var card = finished.IndexOf("class=\"card export-panel export-finished\"", StringComparison.Ordinal);
        Assert.True(card > 0 && card < finished.IndexOf("host-controls", StringComparison.Ordinal), finished);
        Assert.Equal(card, finished.IndexOf("class=\"card", StringComparison.Ordinal));
        // Before: a plain card after the host controls and the settings, just above the danger zone.
        var plain = active.IndexOf("class=\"card export-panel\"", StringComparison.Ordinal);
        Assert.True(plain > active.IndexOf("host-controls", StringComparison.Ordinal), active);
        Assert.True(plain < active.IndexOf("danger-zone", StringComparison.Ordinal), active);
        Assert.DoesNotContain("export-finished", active);
        // Players get no export, in any state.
        foreach (var player in new[] { "active", "paused", "finished" }.Select(state => Page(state, "player")))
        {
            Assert.DoesNotContain("export-panel", player);
            Assert.DoesNotContain("/export/", player);
        }
    }

    [Theory]
    [InlineData("en", "403 {\"error\":\"not_host\"}", "Only the host can do that.")]
    [InlineData("de", "403 {\"error\":\"not_host\"}", "Das darf nur der Host.")]
    [InlineData("en", "401 ", "Please sign in again.")]
    [InlineData("de", "404 {\"error\":\"not_found\"}", "Nicht gefunden.")]
    public void A_refused_download_says_why_instead_of_saving_the_error_as_a_file(string language, string reply, string text)
    {
        var html = Run(language, """
            const note = el('div');
            await saveExport('/api/adventures/7/export/json', note);
            return note.html();
            """, new() { ["/api/adventures/7/export/json"] = reply });

        Assert.Contains("msg-error", html);
        Assert.Contains(text, html);
    }

    [Fact]
    public void A_downloaded_export_stays_readable_for_a_minute_or_until_the_next_one_starts()
    {
        var shown = Run("en", """
            const created = [], revoked = [], delays = [], clicks = [];
            globalThis.URL = { createObjectURL: () => { created.push(`blob:${created.length}`); return created.at(-1); }, revokeObjectURL: (u) => revoked.push(u) };
            globalThis.setTimeout = (f, ms) => { delays.push(ms); return delays.length; };
            document.body = { append: () => {} };
            const proto = Object.getPrototypeOf(el('a'));
            proto.click = function () { clicks.push(this.html()); };
            proto.remove = () => {};
            const note = el('div');
            await saveExport('/api/adventures/7/export/markdown', note);
            const afterFirst = revoked.length;
            await saveExport('/api/adventures/7/export/markdown', note);
            return JSON.stringify({ created, revoked, afterFirst, delays, clicks: clicks.length, note: note.html() });
            """, new() { ["/api/adventures/7/export/markdown"] = "200 # The Sunken Crown" });

        // iOS Safari reads the file only once the user confirms: it is not revoked at once, but after a minute or when the next export starts.
        Assert.Equal("""{"created":["blob:0","blob:1"],"revoked":["blob:0"],"afterFirst":0,"delays":[60000,60000],"clicks":2,"note":"<div></div>"}""", shown);
    }

    [Theory]
    [InlineData("en", "Story", "Data")]
    [InlineData("de", "Geschichte", "Daten")]
    public void Admins_export_any_adventure_from_the_list_of_all_adventures(string language, string story, string data)
    {
        var replies = new Dictionary<string, string>
        {
            ["/api/admin/adventures"] = "200 " + Json(new[]
            {
                new
                {
                    id = 7, title = "The Sunken Crown", state = "finished", hostName = "alice", playerCount = 2, createdAt = "2026-12-20T10:00:00Z",
                    lastActivityAt = "2026-12-21T09:30:00Z", failedJobs = 0,
                    usage = new { calls = 0, promptTokens = 0, completionTokens = 0, reasoningTokens = 0, estimatedCalls = 0, totalTokens = 0 },
                },
            }),
            ["/api/admin/turn-final-jobs"] = "200 []",
        };

        var html = Run(language, "return (await adminAdventuresView()).html();", replies);

        Assert.Contains($"<a class=\"btn btn-small\" href=\"/api/admin/adventures/7/export/markdown\" download=\"\">{story}</a>", html);
        Assert.Contains($"<a class=\"btn btn-small\" href=\"/api/admin/adventures/7/export/json\" download=\"\">{data}</a>", html);
    }
}
