using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The admin screens of #30 in the browser: the settings screen shows every server-wide setting with its description in the UI language, and
/// the all-adventures page shows each adventure's last activity and its given-up background work, which the server-wide list explains with what
/// skipping it means. Runs the real ES modules in Jint with canned API replies, as <see cref="UsageDisplayTests"/> does.
/// </summary>
public sealed class AdminToolingUiTests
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
          return {
            status, ok: status < 400,
            headers: { get: () => body ? 'application/json' : 'text/plain' },
            json: async () => JSON.parse(body),
          };
        };
        """;

    private static string Run(string language, string script, Dictionary<string, string> replies)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("dictionaries", new Dictionary<string, string>
        {
            ["de"] = File.ReadAllText(Path.Join(i18n, "de.json")),
            ["en"] = File.ReadAllText(Path.Join(i18n, "en.json")),
        });
        engine.SetValue("replies", replies);
        engine.Execute(Browser);
        engine.SetValue("lang", language);
        engine.Modules.Add("harness",
            $$"""
            import { setLanguage } from './js/i18n.js';
            import { settingsView } from './js/views/settings.js';
            import { adminAdventuresView } from './js/views/adventures.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static readonly Dictionary<string, string> SettingsReply = new()
    {
        ["/api/admin/settings"] = "200 " + Json(new
        {
            registrationOpen = false, maxPlayersCeiling = 8, actionMaxLength = 5000, callLogRetentionDays = 7, chapterFallbackRounds = 25,
        }),
    };

    [Theory]
    [InlineData("en", "Chapter after at most (rounds)", "(2–100; default 10)", "Keep call log entries for (days)")]
    [InlineData("de", "Kapitel nach spätestens (Runden)", "(2–100; Standard 10)", "Aufrufprotokoll aufbewahren (Tage)")]
    public void The_settings_screen_shows_every_setting_with_its_value_and_description(string language, string chapter, string chapterRange, string retention)
    {
        var html = Run(language, "return (await settingsView()).html();", SettingsReply);

        Assert.Contains(chapter, html);
        Assert.Contains(chapterRange, html);
        Assert.Contains(retention, html);
        Assert.Contains("id=\"setting-chapterFallbackRounds\" min=\"2\" max=\"100\" step=\"1\" value=\"25\"", html);
        Assert.Contains("id=\"setting-maxPlayersCeiling\" min=\"1\" max=\"20\" step=\"1\" value=\"8\"", html);
        Assert.Contains("id=\"setting-actionMaxLength\" min=\"1000\" max=\"100000\" step=\"1000\" value=\"5000\"", html);
        Assert.Contains("id=\"setting-callLogRetentionDays\" min=\"1\" max=\"365\" step=\"1\" value=\"7\"", html);
        // Registration is closed: the box is not checked.
        Assert.Contains("<input type=\"checkbox\" id=\"setting-registrationOpen\"></input>", html);
    }

    private static Dictionary<string, string> AdventuresPage(int failedJobs, string hook) => new()
    {
        ["/api/admin/adventures"] = "200 " + Json(new[]
        {
            new
            {
                id = 7, title = "The Sunken Crown", state = "active", hostName = "alice", playerCount = 2, createdAt = "2026-12-20T10:00:00Z",
                lastActivityAt = "2026-12-21T09:30:00Z", failedJobs,
                usage = new { calls = 0, promptTokens = 0, completionTokens = 0, reasoningTokens = 0, estimatedCalls = 0, totalTokens = 0 },
            },
        }),
        ["/api/admin/turn-final-jobs"] = "200 " + (failedJobs == 0 ? "[]" : Json(new[]
        {
            new
            {
                id = 3, adventureId = 7, adventureTitle = "The Sunken Crown", round = 4, hook, error = "connection_failed", attempts = 8,
                failedAt = "2026-12-21T09:00:00Z",
            },
        })),
    };

    [Theory]
    [InlineData("en", "mechanics", "Mechanics", "[en:1] given up", "this round's mechanics (HP, conditions, items) are never applied", "Retry", "Skip")]
    [InlineData("de", "archivist", "Archivar", "[de:1] aufgegeben", "Diese Runde hat kein Gedächtnis, bis du", "Erneut versuchen", "Überspringen")]
    public void The_adventure_list_shows_last_activity_and_given_up_work_with_what_skipping_means(string language, string hook, string hookName,
        string count, string skipMeans, string retry, string skip)
    {
        var html = Run(language, "return (await adminAdventuresView()).html();", AdventuresPage(1, hook));

        Assert.Contains($"[{language}-date:2026-12-21T09:30]", html);
        Assert.Contains($">{count}</button>", html);
        Assert.Contains($"<span class=\"badge badge-locked\">{hookName}</span>", html);
        Assert.Contains("connection_failed", html);
        Assert.Contains(skipMeans, html);
        Assert.Contains($">{retry}</button>", html);
        Assert.Contains($">{skip}</button>", html);
        Assert.Contains("href=\"#/admin/adventures/7/calls\"", html);
        Assert.Contains("href=\"#/admin/adventures/7/memory\"", html);
    }

    [Fact]
    public void Without_given_up_work_the_list_says_so_and_the_row_has_no_count()
    {
        var html = Run("en", "return (await adminAdventuresView()).html();", AdventuresPage(0, "archivist"));

        Assert.Contains("No given-up work.", html);
        Assert.DoesNotContain("given up</button>", html);
    }
}
