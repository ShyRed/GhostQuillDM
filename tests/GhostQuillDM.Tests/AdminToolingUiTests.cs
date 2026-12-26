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
            import { changedSettings, settingsView } from './js/views/settings.js';
            import { adminAdventureRows, adminAdventuresView } from './js/views/adventures.js';
            import { systemView } from './js/views/system.js';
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
    [InlineData("de", "Kapitel endet spätestens nach (Runden)", "(2–100; Standard 10)", "Aufrufprotokoll aufbewahren (Tage)")]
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

    [Theory]
    [InlineData("en", "GhostQuillDM version")]
    [InlineData("de", "GhostQuillDM-Version")]
    public void The_system_page_shows_the_version_with_its_short_commit(string language, string label)
    {
        var html = Run(language, "return (await systemView()).html();", new Dictionary<string, string>(SettingsReply)
        {
            ["/api/admin/backups"] = "200 []",
            ["/api/admin/diagnostics"] = "200 " + Json(new
            {
                version = "0.1.0-beta.1+af1900057380ba96", runtime = ".NET 11.0.1", nativeAot = true, invariantGlobalization = true,
                sqliteVersion = "3.53.4", checks = Array.Empty<object>(),
            }),
        });

        Assert.Contains($"<dt>{label}</dt><dd>0.1.0-beta.1 (af19000)</dd>", html);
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
                failedAt = "2026-12-21T09:00:00Z", hookRegistered = true,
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
        Assert.Contains("(connection_failed)", html);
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

    [Fact]
    public void Saving_sends_only_the_settings_changed_on_the_screen()
    {
        var shown = Run("en", """
            const loaded = { registrationOpen: true, maxPlayersCeiling: 6, actionMaxLength: 20000, callLogRetentionDays: 30, chapterFallbackRounds: 10 };
            const changed = changedSettings(loaded, { ...loaded, maxPlayersCeiling: 8 });
            const none = changedSettings(loaded, { ...loaded });
            return JSON.stringify(changed) + '|' + JSON.stringify(none);
            """, []);

        // Another admin's retention saved meanwhile stays: this save names the ceiling only.
        Assert.Equal("""{"maxPlayersCeiling":8}|{}""", shown);
    }

    [Theory]
    [InlineData("", "activity", "3,1,2")]
    [InlineData("active", "activity", "3,1")]
    [InlineData("", "created", "2,1,3")]
    [InlineData("", "title", "1,3,2")]
    [InlineData("setup", "title", "2")]
    [InlineData("", "", "3,1,2")]
    public void The_adventure_list_filters_by_state_and_sorts_by_activity_creation_or_title(string state, string sort, string expected)
    {
        // Adventure 3 was active half a second after adventure 1; JSON drops the fraction's trailing zeros, so the text alone would sort them wrongly.
        var shown = Run("en", $$"""
            const adventures = [
              { id: 1, title: 'Alpha', state: 'active', createdAt: '2026-12-20T10:00:00+00:00', lastActivityAt: '2026-12-21T10:00:59+00:00' },
              { id: 2, title: 'Zeta', state: 'setup', createdAt: '2026-12-20T11:00:00+00:00', lastActivityAt: '2026-12-20T11:00:00+00:00' },
              { id: 3, title: 'Mira', state: 'active', createdAt: '2026-12-19T09:00:00+00:00', lastActivityAt: '2026-12-21T10:00:59.5+00:00' },
            ];
            return adminAdventureRows(adventures, '{{state}}', '{{sort}}').map((a) => a.id).join(',');
            """, []);

        Assert.Equal(expected, shown);
    }

    [Fact]
    public void A_job_of_a_hook_no_longer_registered_offers_only_skip()
    {
        var page = AdventuresPage(1, "ghost");
        page["/api/admin/turn-final-jobs"] = page["/api/admin/turn-final-jobs"].Replace("\"hookRegistered\":true", "\"hookRegistered\":false", StringComparison.Ordinal);

        var html = Run("en", "return (await adminAdventuresView()).html();", page);

        Assert.Contains("it cannot be retried, only skipped", html);
        Assert.DoesNotContain(">Retry</button>", html);
        Assert.Contains(">Skip</button>", html);
    }
}
