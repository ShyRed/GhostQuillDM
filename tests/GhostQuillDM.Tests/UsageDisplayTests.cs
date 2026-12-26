using System.Text.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The browser's usage display (#29): token numbers are formatted by the browser's <c>Intl</c> in the UI language, labels come from the
/// German or English dictionary, and a failed usage request leaves the page around it working. Runs the real ES modules in Jint with a
/// stand-in <c>Intl</c> that shows which language it was asked for, and a <c>fetch</c> that serves the real dictionaries and canned API
/// replies.
/// </summary>
public sealed partial class UsageDisplayTests
{
    private const string Browser =
        """
        globalThis.Intl = {
          NumberFormat: class { constructor(locale) { this.locale = locale; } format(n) { return `[${this.locale}:${n}]`; } },
          DateTimeFormat: class { constructor(locale) { this.locale = locale; } format(d) { return `[${this.locale}-date:${d.toISOString().slice(0, 10)}]`; } },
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

    /// <summary>
    /// Runs <paramref name="script"/>, an async module body that ends with <c>return</c> of a string, in <paramref name="language"/>.
    /// <paramref name="replies"/> maps API URLs to "status body"; any other URL gets a 500.
    /// </summary>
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
            import { usageFacts, usageLoader, usageTotal } from './js/views/usage.js';
            import { adminAdventuresView, contextWarning as adventureContextWarning } from './js/views/adventures.js';
            import { calibrationLines, contextHint, contextWarning, providersView } from './js/views/providers.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return CellBox().Replace(TableNotes().Replace(engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString(), ""), "$1$2");
    }

    // What a table has for screen readers and narrow screens is left out here: TableCardsTests looks at that.
    [GeneratedRegex("(?<=<(?:table|thead|tbody|tr|th|td)\\b[^>]*) (?:role|scope|data-label)=\"[^\"]*\"")]
    private static partial Regex TableNotes();

    [GeneratedRegex("(<t[hd][^>]*>)<div class=\"cell\">|</div>(</t[hd]>)")]
    private static partial Regex CellBox();

    private static (string Facts, string Total) Show(string language, string usage)
    {
        var shown = Run(language, $"const usage = {usage}; return usageFacts(usage).html() + '|' + usageTotal(usage);");
        var cut = shown.LastIndexOf('|');
        return (shown[..cut], shown[(cut + 1)..]);
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private const string Reported =
        "{ calls: 3, promptTokens: 1234567, completionTokens: 4321, reasoningTokens: 0, estimatedCalls: 0, totalTokens: 1238888 }";

    private static readonly object Estimated = new
    {
        calls = 2, promptTokens = 200, completionTokens = 40, reasoningTokens = 10, estimatedCalls = 1, totalTokens = 240,
    };

    [Fact]
    public void English_totals_use_the_browsers_english_number_format_and_english_labels()
    {
        var (facts, total) = Show("en", Reported);

        Assert.Equal("[en:1238888]", total);
        Assert.Contains("<dt>Prompt tokens</dt><dd class=\"num\">[en:1234567]</dd>", facts);
        Assert.Contains("<dt>Completion tokens</dt><dd class=\"num\">[en:4321]</dd>", facts);
        Assert.Contains("<dt>Total tokens</dt><dd class=\"num\">[en:1238888]</dd>", facts);
        Assert.Contains("<dt>LLM calls</dt><dd class=\"num\">[en:3]</dd>", facts);
        Assert.DoesNotContain("thinking", facts);
        Assert.DoesNotContain("estimate", facts);
    }

    [Fact]
    public void German_totals_use_the_browsers_german_number_format_and_german_labels()
    {
        var (facts, total) = Show("de", Reported);

        Assert.Equal("[de:1238888]", total);
        Assert.Contains("<dt>Prompt-Tokens</dt><dd class=\"num\">[de:1234567]</dd>", facts);
        Assert.Contains("<dt>Antwort-Tokens</dt><dd class=\"num\">[de:4321]</dd>", facts);
        Assert.Contains("<dt>Tokens gesamt</dt><dd class=\"num\">[de:1238888]</dd>", facts);
        Assert.Contains("<dt>LLM-Aufrufe</dt><dd class=\"num\">[de:3]</dd>", facts);
    }

    [Theory]
    [InlineData("en", "≈ [en:240]", "Estimated calls: [en:1] of [en:2],", "<dt>Of these, thinking</dt><dd class=\"num\">[en:10]</dd>")]
    [InlineData("de", "≈ [de:240]", "Geschätzte Aufrufe: [de:1] von [de:2],", "<dt>Davon Denken</dt><dd class=\"num\">[de:10]</dd>")]
    public void Totals_with_estimated_calls_are_marked_and_thinking_tokens_get_their_own_row(
        string language, string expectedTotal, string expectedNote, string expectedThinking)
    {
        var (facts, total) = Show(language, Json(Estimated));

        Assert.Equal(expectedTotal, total);
        Assert.Contains(expectedNote, facts);
        Assert.Contains(expectedThinking, facts);
    }

    [Theory]
    [InlineData("en", "The token usage could not be loaded.")]
    [InlineData("de", "Der Token-Verbrauch konnte nicht geladen werden.")]
    public void A_failed_usage_request_shows_one_line_instead_of_the_numbers(string language, string expected)
    {
        var shown = Run(language,
            "const usage = usageLoader(() => Promise.reject(new Error('500')), usageFacts); await usage.refresh(); return usage.node.html();");

        Assert.Equal($"""<div class="usage-box"><p class="muted">{expected}</p></div>""", shown);
    }

    [Fact]
    public void The_admins_adventure_list_shows_each_total_that_opens_to_its_breakdown()
    {
        var adventures = Json(new[]
        {
            new { id = 7, title = "The Sunken Crown", state = "active", hostName = "alice", playerCount = 1, createdAt = "2026-12-20T10:00:00Z",
                lastActivityAt = "2026-12-21T10:00:00Z", failedJobs = 0, usage = Estimated },
        });

        var html = Run("en", "return (await adminAdventuresView()).html();", new() { ["/api/admin/adventures"] = $"200 {adventures}" });

        Assert.Contains("<th class=\"num\">Tokens</th>", html);
        // A disclosure, not a hover tooltip: reachable by touch and keyboard, with thinking tokens and the estimate note.
        Assert.Contains("<td class=\"num\"><details class=\"usage-details\"><summary>≈ [en:240]</summary>", html);
        Assert.Contains("<dt>Of these, thinking</dt><dd class=\"num\">[en:10]</dd>", html);
        Assert.Contains("Estimated calls: [en:1] of [en:2],", html);
    }

    private static readonly Dictionary<string, string> ProvidersPage = new()
    {
        ["/api/admin/providers"] = "200 " + Json(new[]
        {
            new { id = 1, name = "Alpha box", baseUrl = "http://127.0.0.1:1/v1", hasApiKey = false, narrationModel = "m", contextSize = 8192, maxParallel = 1 },
        }),
    };

    [Theory]
    [InlineData("en", "Alpha box", "(earlier name)", "(deleted provider)", "The calls of the last [en:30] days", "since [en-date:2026-11-20]")]
    [InlineData("de", "Alpha box", "(früherer Name)", "(gelöschter Anbieter)", "Die Aufrufe der letzten [de:30] Tage", "seit [de-date:2026-11-20]")]
    public void The_providers_page_shows_the_totals_per_provider_with_former_names_marked(
        string language, string current, string earlier, string deleted, string intro, string since)
    {
        var report = Json(new
        {
            retentionDays = 30,
            since = "2026-11-20T10:00:00Z",
            providers = new[]
            {
                new { providerId = 1, providerName = "Alpha box", nameStatus = "current", usage = Estimated },
                new { providerId = 1, providerName = "Zeta box", nameStatus = "earlier", usage = Estimated },
                new { providerId = 2, providerName = "Gone box", nameStatus = "deleted", usage = Estimated },
            },
        });
        var replies = new Dictionary<string, string>(ProvidersPage) { ["/api/admin/usage"] = $"200 {report}" };

        var html = Run(language, "return (await providersView()).html();", replies);

        Assert.Contains($"<tr><th>{current}</th><td class=\"num\">[{language}:2]</td><td class=\"num\">[{language}:200]</td>", html);
        Assert.Contains($"<th>Zeta box <small class=\"muted\">{earlier}</small></th>", html);
        Assert.Contains($"<th>Gone box <small class=\"muted\">{deleted}</small></th>", html);
        Assert.Contains($"<td class=\"num\">≈ [{language}:240]</td>", html);
        Assert.Contains(intro, html);
        Assert.Contains(since, html);
    }

    [Fact]
    public void A_failed_usage_request_leaves_the_providers_page_and_its_provider_list_working()
    {
        var html = Run("en", "return (await providersView()).html();", ProvidersPage);

        Assert.Contains("<th>Alpha box</th>", html);
        Assert.Contains("Add provider", html);
        Assert.Contains("<p class=\"muted\">The token usage could not be loaded.</p>", html);
    }

    [Theory]
    [InlineData("en", "too small", "A context of [en:2048] tokens leaves no room for a usable DM turn", "at least about [en:5000] tokens")]
    [InlineData("de", "zu klein", "Ein Kontext von [de:2048] Tokens lässt keinen Platz für einen brauchbaren DM-Zug", "mindestens etwa [de:5000] Tokens")]
    public void The_providers_page_warns_of_a_context_too_small_for_a_usable_dm_turn(string language, string badge, string warning, string minimum)
    {
        var replies = new Dictionary<string, string>
        {
            ["/api/admin/providers"] = "200 " + Json(new object[]
            {
                new { id = 1, name = "Tiny box", baseUrl = "http://127.0.0.1:1/v1", hasApiKey = false, narrationModel = "m", contextSize = 2048, maxParallel = 1,
                    dmContextMinimum = 5000, calibrations = Array.Empty<object>() },
                new { id = 2, name = "Big box", baseUrl = "http://127.0.0.1:2/v1", hasApiKey = false, narrationModel = "m", contextSize = 8192, maxParallel = 1,
                    dmContextMinimum = 5000, calibrations = Array.Empty<object>() },
            }),
        };

        var html = Run(language, "return (await providersView()).html();", replies);
        var shown = Run(language, "return contextWarning(2048, 5000).html() + '|' + (contextWarning(8192, 5000) === null);");

        Assert.Contains($"<td class=\"num\">[{language}:2048] <small class=\"badge badge-danger\">{badge}</small></td>", html);
        Assert.Contains($"<td class=\"num\">[{language}:8192]</td>", html);
        Assert.Contains(warning, shown);
        Assert.Contains(minimum, shown);
        Assert.StartsWith("<p class=\"msg msg-error\" role=\"alert\">", shown);
        Assert.EndsWith("|true", shown);
    }

    [Theory]
    [InlineData("en", "fake-7b, English: [en:3.85] characters per token, from [en:12] calls", "Not measured yet")]
    [InlineData("de", "fake-7b, Englisch: [de:3.85] Zeichen pro Token, aus [de:12] Aufrufen", "Noch nicht gemessen")]
    public void The_providers_form_shows_what_the_server_measured_of_each_model(string language, string line, string none)
    {
        var shown = Run(language, """
            const provider = { calibrations: [{ model: 'fake-7b', language: 'en', promptCharsPerToken: 3.8512, promptSamples: 12 },
              { model: 'fake-utility', language: 'en', promptCharsPerToken: null, promptSamples: 0, overflows: 1 }] };
            return calibrationLines(provider).html() + '|' + calibrationLines({ calibrations: [] }).html();
            """);

        Assert.Contains($"<li class=\"muted\">{line}</li>", shown);
        Assert.Contains(none, shown);
        Assert.Contains(language == "de" ? "fake-utility, Englisch: wieder vorsichtig geschätzt" : "fake-utility, English: back to the cautious estimate", shown);
    }

    [Theory]
    [InlineData("en", "This adventure needs a context of at least about [en:6021] tokens for a usable DM turn, but its provider has [en:2048]")]
    [InlineData("de", "Dieses Abenteuer braucht für einen brauchbaren DM-Zug einen Kontext von mindestens etwa [de:6021] Tokens, sein Anbieter hat aber [de:2048]")]
    public void The_hosts_adventure_page_warns_when_the_adventure_needs_more_context_than_its_provider_has(string language, string warning)
    {
        var replies = new Dictionary<string, string>
        {
            ["/api/adventures/7/dm-context"] = "200 " + Json(new { minimum = 6021, contextSize = 2048, tooSmall = true }),
            ["/api/adventures/8/dm-context"] = "200 " + Json(new { minimum = 6021, contextSize = 16384, readLimit = 2600, tooSmall = false, cramped = false }),
            ["/api/adventures/9/dm-context"] = "200 " + Json(new { minimum = 6021, contextSize = 8192, readLimit = 300, tooSmall = false, cramped = true }),
        };

        var shown = Run(language, """
            const small = adventureContextWarning(7);
            const fits = adventureContextWarning(8);
            const cramped = adventureContextWarning(9);
            for (let i = 0; i < 20; i++) await Promise.resolve();
            return small.html() + '|' + fits.html() + '|' + cramped.html() + '|' + contextHint(8192).html() + '|' + (contextHint(16384) === null);
            """, replies);

        var parts = shown.Split('|');
        Assert.Contains(warning, parts[0]);
        Assert.Contains("<p class=\"msg msg-error\" role=\"alert\">", parts[0]);
        Assert.Equal("<div aria-live=\"polite\"></div>", parts[1]);
        Assert.Contains($"[{language}:300]", parts[2]);
        Assert.Contains("16k (16", parts[2]);
        Assert.Contains("<p class=\"msg msg-info\" role=\"status\">", parts[3]);
        Assert.Contains("16k (16", parts[3]);
        Assert.Equal("true", parts[4]);
    }
}
