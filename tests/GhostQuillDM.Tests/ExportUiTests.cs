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
        Object.getPrototypeOf(document.createElement('x')).addEventListener = () => {};
        globalThis.fetch = async (url) => {
          if (url.startsWith('i18n/')) return { ok: true, json: async () => JSON.parse(dictionaries[url.includes('/de.') ? 'de' : 'en']) };
          const reply = replies[url] ?? '500';
          const [status, body] = [Number(reply.slice(0, 3)), reply.slice(4)];
          return { status, ok: status < 400, headers: { get: () => 'application/json' }, json: async () => JSON.parse(body) };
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
            import { adminAdventuresView, exportPanel } from './js/views/adventures.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    [Theory]
    [InlineData("en", "Export", "This adventure is finished. Take its story with you", "Download the story so far", "Story (Markdown)", "All data (JSON)",
        "the campaign bible and every DM-only secret")]
    [InlineData("de", "Exportieren", "Dieses Abenteuer ist beendet. Nimm seine Geschichte mit", "Lade die bisherige Geschichte", "Geschichte (Markdown)",
        "Alle Daten (JSON)", "die Kampagnenbibel und jedes Geheimnis nur für den DM")]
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
