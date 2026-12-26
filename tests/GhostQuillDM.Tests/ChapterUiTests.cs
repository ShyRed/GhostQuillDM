using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The chapters in the browser (#21): the host's chapter card on the adventure page (the open chapter and "end chapter", or the round it ends with)
/// and the admins' memory view of the chapters and the synopsis with its history, in German and English. Runs the real ES modules in Jint with canned
/// API replies, as <see cref="AdminToolingUiTests"/> does.
/// </summary>
public sealed class ChapterUiTests
{
    private const string Browser =
        """
        globalThis.document.documentElement = {};
        globalThis.setTimeout = () => 0;
        globalThis.clearTimeout = () => {};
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
            import { el } from './js/dom.js';
            import { chapterFacts } from './js/views/adventure-page.js';
            import { memoryView } from './js/views/memory.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    [Theory]
    [InlineData("en", "Chapter 3 began with round 21: 4 rounds so far.", "after 10 rounds at the latest", "End chapter", "The chapter ends with round 25",
        "This chapter has just begun")]
    [InlineData("de", "Kapitel 3 begann mit Runde 21: bisher 4 Runden.", "spätestens nach 10 Runden", "Kapitel beenden", "Das Kapitel endet mit Runde 25",
        "Dieses Kapitel hat gerade erst begonnen")]
    public void The_host_sees_the_open_chapter_and_ends_it_or_learns_the_round_it_ends_with(string language, string open, string hint, string end,
        string ending, string justStarted)
    {
        var html = Run(language, """
            const facts = (endsWith, canEnd) => el('div', {}, ...chapterFacts({ number: 3, fromRound: 21, rounds: 4, endsWith, fallbackRounds: 10, canEnd },
              () => {})).html();
            return [facts(null, true), facts(25, true), facts(null, false)].join('\n---\n');
            """);

        var parts = html.Split("\n---\n");
        Assert.Contains(open, parts[0]);
        Assert.Contains(hint, parts[0]);
        Assert.Contains($"<button type=\"button\" class=\"btn\">{end}</button>", parts[0]);
        Assert.DoesNotContain("<button", parts[1]);
        Assert.Contains(ending, parts[1]);
        // No round of the chapter is final yet: no button, it says why.
        Assert.DoesNotContain("<button", parts[2]);
        Assert.Contains(justStarted, parts[2]);
    }

    [Theory]
    [InlineData("en", "Chapters and synopsis", "Up to chapter 2, round 5", "Earlier versions (1)", "Chapter 2", "rounds 3–5", "Ended by the host",
        "Round limit", "pinned")]
    [InlineData("de", "Kapitel und Synopsis", "Bis Kapitel 2, Runde 5", "Frühere Fassungen (1)", "Kapitel 2", "Runden 3–5", "Vom Host beendet",
        "Rundengrenze", "festgelegt")]
    public void Admins_see_the_chapters_and_the_synopsis_with_its_history(string language, string title, string covers, string history, string chapter,
        string rounds, string host, string fallback, string pinned)
    {
        var memory = new
        {
            adventureId = 7, title = "The Sunken Crown", rounds = Array.Empty<object>(), memories = Array.Empty<object>(), threads = Array.Empty<object>(),
            jobs = Array.Empty<object>(), cards = Array.Empty<object>(),
            chapters = new object[]
            {
                new { number = 1, firstRound = 0, lastRound = 2, closedBy = "fallback", summary = "CHAPTER-ONE <b>", roundsSummarized = 3, pinned = false, closedAt = "2026-12-01T00:00:00Z" },
                new { number = 2, firstRound = 3, lastRound = 5, closedBy = "host", summary = "CHAPTER-TWO", roundsSummarized = 3, pinned = true, closedAt = "2026-12-02T00:00:00Z" },
            },
            synopses = new object[]
            {
                new { throughRound = 5, chapters = 2, text = "SYNOPSIS-NOW", pinned = false, createdAt = "2026-12-02T00:00:00Z" },
                new { throughRound = 2, chapters = 1, text = "SYNOPSIS-BEFORE", pinned = false, createdAt = "2026-12-01T00:00:00Z" },
            },
            chapterJobs = new object[] { new { round = 6, state = "failed", attempts = 3, error = "chapter_invalid" } },
        };
        var html = Run(language, "return (await memoryView({}, 7)).html();", new() { ["/api/admin/adventures/7/memory"] = "200 " + Json(memory) });

        Assert.Contains(title, html);
        Assert.Contains(covers, html);
        Assert.Contains(history, html);
        Assert.True(html.IndexOf("SYNOPSIS-NOW", StringComparison.Ordinal) < html.IndexOf("SYNOPSIS-BEFORE", StringComparison.Ordinal));
        // Newest chapter first, each with its rounds and why it closed; model text is text, never HTML.
        Assert.True(html.IndexOf("CHAPTER-TWO", StringComparison.Ordinal) < html.IndexOf("CHAPTER-ONE", StringComparison.Ordinal));
        Assert.Contains(chapter, html);
        Assert.Contains(rounds, html);
        Assert.Contains(host, html);
        Assert.Contains(fallback, html);
        Assert.Contains(pinned, html);
        Assert.Contains("CHAPTER-ONE &lt;b&gt;", html);
        // The chapters job given up, with its error in the UI language.
        Assert.Contains(language == "de" ? "aufgegeben" : "given up", html);
        Assert.Contains(language == "de" ? "Die Antwort für die Kapitelzusammenfassung war leer." : "The chapter summary's reply was empty.", html);
    }

    [Theory]
    [InlineData("en", "waits until the host chooses a provider")]
    [InlineData("de", "wartet, bis der Host einen Anbieter wählt")]
    public void Admins_see_that_memory_work_waits_for_a_provider_and_the_page_looks_again_only_now_and_then(string language, string waits)
    {
        object Memory(bool waiting) => new
        {
            adventureId = 7, title = "The Sunken Crown", rounds = Array.Empty<object>(), memories = Array.Empty<object>(), threads = Array.Empty<object>(),
            cards = Array.Empty<object>(), chapters = Array.Empty<object>(), synopses = Array.Empty<object>(),
            jobs = new object[] { new { round = 4, state = "pending", attempts = 1, error = "no_provider", waitingForProvider = waiting } },
            chapterJobs = new object[] { new { round = 4, state = "pending", attempts = 0, waitingForProvider = false } },
        };
        string Shown(bool waiting) => Run(language, """
            const waits = [];
            globalThis.setTimeout = (_, ms) => { waits.push(ms); return 0; };
            const html = (await memoryView({}, 7)).html();
            return `${waits.join()}|${html}`;
            """, new() { ["/api/admin/adventures/7/memory"] = "200 " + Json(Memory(waiting)) });

        var html = Shown(waiting: true);
        // The chapters' job behind the Archivist's waits with it; the page does not ask every two seconds for either.
        Assert.StartsWith("30000|", html);
        Assert.Contains(waits, html);
        // The host's instruction ("choose a provider in the settings") is not the admin's.
        Assert.DoesNotContain(language == "de" ? "Wähle zuerst in den Einstellungen" : "Choose a provider in the settings", html);
        var running = Shown(waiting: false);
        Assert.StartsWith("2000|", running);
        Assert.DoesNotContain(waits, running);
    }
}
