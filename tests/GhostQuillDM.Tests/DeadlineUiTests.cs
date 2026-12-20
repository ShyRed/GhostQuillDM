using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The turn deadline in the browser (#12, wwwroot/js/deadline.js): the time left and the host's setting, handed to the browser's Intl in the
/// UI language (English and German) with the right unit and number, and the live line of the round's phase panel. The real ES modules run in
/// a JavaScript engine with the minimal DOM of <see cref="StoryPanelTests"/> and both dictionaries; the engine has no working Intl, so a stand-in
/// records what it was asked to word as "language:number unit" (the real wording is the browser's, checked by clicking through).
/// </summary>
public sealed class DeadlineUiTests : IDisposable
{
    private const string Harness =
        """
        globalThis.timers = [];
        globalThis.setTimeout = (callback) => { timers.push(callback); return timers.length; };
        globalThis.clearTimeout = () => {};
        globalThis.intervals = [];
        globalThis.setInterval = (callback) => { intervals.push(callback); return intervals.length; };
        globalThis.clearInterval = (id) => { intervals[id - 1] = null; };
        globalThis.tick = () => { for (const callback of intervals) callback?.(); };
        globalThis.Intl = {
          RelativeTimeFormat: class { constructor(lang, o) { this.lang = lang; this.o = o; } format(n, unit) { return `${this.lang}:${this.o.numeric}:${n} ${unit}`; } },
          NumberFormat: class { constructor(lang, o) { this.lang = lang; this.o = o; } format(n) { return `${this.lang}:${n} ${this.o.unit}`; } },
          DateTimeFormat: class { format() { return 'TIME'; } },
        };
        globalThis.localStorage = { getItem: () => null, setItem: () => {} };
        globalThis.navigator = { language: 'en' };
        document.documentElement = {};
        globalThis.answers = {};
        globalThis.fetch = async (url) => {
          const answer = url === 'i18n/de.json' ? german : url.startsWith('i18n/') ? english : answers[url];
          return { status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => answer };
        };
        """;

    private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

    public DeadlineUiTests()
    {
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.Execute(Harness);
        _engine.SetValue("englishJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
        _engine.SetValue("germanJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "de.json")));
        _engine.Execute("globalThis.english = JSON.parse(englishJson); globalThis.german = JSON.parse(germanJson);");
        _engine.Modules.Add("harness", """
            import { deadlineLine, formatDuration, formatRemaining } from './js/deadline.js';
            import { setLanguage } from './js/i18n.js';
            import { phasePanel } from './js/views/feed.js';
            Object.assign(globalThis, { deadlineLine, formatDuration, formatRemaining, setLanguage, phasePanel });
            """);
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    private string Eval(string language, string expression)
    {
        _engine.Execute($"setLanguage('{language}').then(() => {{ globalThis.result = String({expression}); }});");
        _engine.Advanced.ProcessTasks();
        return _engine.Evaluate("result").AsString();
    }

    [Theory]
    [InlineData("en", 5.5 * 3600, "en:always:5 hour")]
    [InlineData("de", 5.5 * 3600, "de:always:5 hour")]
    [InlineData("en", 3 * 86400 + 3600, "en:always:3 day")]
    [InlineData("de", 47 * 3600, "de:always:47 hour")]
    [InlineData("en", 119, "en:always:119 second")]
    [InlineData("en", 130, "en:always:2 minute")]
    [InlineData("en", -5, "en:always:0 second")]
    public void The_time_left_is_worded_by_the_browser_in_the_largest_unit_of_which_two_are_left_rounded_down(string language, double seconds,
        string expected) =>
        Assert.Equal(expected, Eval(language, $"formatRemaining({seconds * 1000})"));

    [Theory]
    [InlineData("en", 1800, "en:30 minute")]
    [InlineData("de", 21600, "de:6 hour")]
    [InlineData("en", 604800, "en:7 day")]
    [InlineData("de", 5400, "de:90 minute")]
    public void The_setting_is_worded_in_the_largest_unit_that_divides_it(string language, int seconds, string expected) =>
        Assert.Equal(expected, Eval(language, $"formatDuration({seconds})"));

    [Fact]
    public void The_phase_panel_counts_the_deadline_down_and_says_when_it_has_passed_or_stands_still()
    {
        var round = """
            { roundId: 8, round: 2, phase: 'players', characters: [{ id: 3, name: 'Mira', player: 'bob', acted: false }], myCharacterId: 3,
              actionMaxLength: 20000, deadline: { at: '2026-12-20T18:00:00Z', remainingMs: 7500000, state: 'running' } }
            """;
        _engine.Execute($$"""
            setLanguage('en').then(() => {
              answers['/api/adventures/1/round'] = {{round}};
              globalThis.panel = phasePanel({ id: 1, role: 'player', state: 'active' }, () => {});
            });
            """);
        _engine.Advanced.ProcessTasks();
        Assert.Equal("Turn deadline: the DM turn starts en:always:2 hour (TIME).", Line());

        _engine.Execute("Date.now = ((start) => () => start + 7500000)(Date.now()); tick();");
        Assert.Equal("The turn deadline has passed: the DM turn starts now.", Line());

        _engine.Execute("""
            answers['/api/adventures/1/round'] = { ...answers['/api/adventures/1/round'], deadline: { at: '2026-12-20T18:00:00Z', remainingMs: 2400000, state: 'paused' } };
            panel.refreshSoon(); for (const callback of timers.splice(0)) callback();
            """);
        _engine.Advanced.ProcessTasks();
        Assert.Equal("The turn deadline stands still while the adventure is paused. Once it is resumed, the DM turn starts en:always:40 minute.", Line());

        Show("{ at: '2026-12-20T18:00:00Z', remainingMs: 180000, state: 'regenerating' }");
        Assert.Equal("The turn deadline stands still while the DM rewrites the last turn. Once the new version is there, the DM turn starts en:always:3 minute.",
            Line());
        // Regenerating stands still: no ticking moves it, however late it gets.
        _engine.Execute("Date.now = ((start) => () => start + 86400000)(Date.now()); tick();");
        Assert.EndsWith("en:always:3 minute.", Line());

        Show("{ at: '2026-12-20T18:00:00Z', remainingMs: 0, state: 'waiting' }");
        Assert.Equal("The turn deadline has passed, but nobody has acted yet: the DM turn starts with the first action.", Line());
    }

    /// <summary>The panel fetches the round again, which now has <paramref name="deadline"/>.</summary>
    private void Show(string deadline)
    {
        _engine.Execute($$"""
            answers['/api/adventures/1/round'] = { ...answers['/api/adventures/1/round'], deadline: {{deadline}} };
            panel.refreshSoon(); for (const callback of timers.splice(0)) callback();
            """);
        _engine.Advanced.ProcessTasks();
    }

    private string Line() => _engine.Evaluate("find(panel.node, (n) => n.classes?.has('deadline')).textContent").AsString();
}
