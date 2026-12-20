using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The round's panel and the characters card of the feed screen (wwwroot/js/views/feed.js) for #13: the Roll button and the roll's result,
/// a Down character's note, and the sheets updating when mechanics apply. The real ES modules run in a JavaScript engine with the minimal DOM
/// of <see cref="StoryPanelTests"/>, the English dictionary, and scripted server answers.
/// </summary>
public sealed class PhasePanelTests : IDisposable
{
    private const string Harness =
        """
        globalThis.timers = [];
        globalThis.setTimeout = (callback) => { timers.push(callback); return timers.length; };
        globalThis.clearTimeout = () => {};
        globalThis.flushTimers = () => { const due = timers; globalThis.timers = []; for (const callback of due) callback(); };
        globalThis.localStorage = { getItem: () => null, setItem: () => {} };
        globalThis.navigator = { language: 'en' };
        document.documentElement = {};
        // The server: answers by method and path; requests are recorded.
        globalThis.requests = [];
        globalThis.answers = {};
        globalThis.fetch = async (url, options = {}) => {
          const method = options.method ?? 'GET';
          requests.push({ method, url, body: options.body ? JSON.parse(options.body) : null });
          const answer = url.startsWith('i18n/') ? dictionary : answers[`${method} ${url}`];
          return { status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => answer };
        };
        """;

    private readonly Engine _engine = new(options => options.EnableModules(WwwRoot()));

    public PhasePanelTests()
    {
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.Execute(Harness);
        _engine.SetValue("dictionaryJson", File.ReadAllText(Path.Join(WwwRoot(), "i18n", "en.json")));
        _engine.Execute("globalThis.dictionary = JSON.parse(dictionaryJson);");
        _engine.Modules.Add("harness", """
            import { phasePanel, partyPanel } from './js/views/feed.js';
            import { setLanguage } from './js/i18n.js';
            globalThis.phasePanel = phasePanel;
            globalThis.partyPanel = partyPanel;
            await setLanguage('en');
            """);
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    private static string WwwRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Join(dir.FullName, "src", "GhostQuillDM", "wwwroot");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new DirectoryNotFoundException("src/GhostQuillDM/wwwroot not found above the test output.");
    }

    /// <summary>Runs <paramref name="script"/>, lets its promises settle, and returns the visible text of <c>panel.node</c>.</summary>
    private string Run(string script)
    {
        _engine.Execute(script);
        _engine.Advanced.ProcessTasks();
        return _engine.Evaluate("visible(panel.node)").AsString();
    }

    private static string Round(string phase, string extra = "") => $$"""
        {
          roundId: 8, round: 2, phase: '{{phase}}', characters: [{ id: 3, name: 'Mira', player: 'bob', acted: false }],
          myCharacterId: 3, actionMaxLength: 20000 {{extra}}
        }
        """;

    private const string Check = ", myChecks: [{ id: '7-0', index: 0, attribute: 'Agility', difficulty: 13 }]";

    private string Open(string round) =>
        Run($"answers['GET /api/adventures/1/round'] = {round}; globalThis.panel = phasePanel({{ id: 1, role: 'player', state: 'active' }}, () => {{}});");

    [Fact]
    public void A_check_request_shows_a_roll_button_and_pressing_it_shows_the_servers_roll_in_place_of_it()
    {
        var offered = Open(Round("players", Check));

        Assert.Contains("The DM asks you to roll Agility against difficulty 13.", offered);
        Assert.True(_engine.Evaluate("button(panel, 'Roll') !== null").AsBoolean());

        var rolled = Run($$"""
            answers['POST /api/adventures/1/roll'] = {{Round("players", ", myChecks: [{ id: '7-0', index: 0, attribute: 'Agility', difficulty: 13, roll: { die: 12, modifier: 0, total: 12, success: false } }]")}};
            button(panel, 'Roll').dispatch('click');
            """);

        Assert.Equal("{\"round\":2,\"check\":\"7-0\"}", _engine.Evaluate("JSON.stringify(requests.at(-1).body)").AsString());
        Assert.Contains("You rolled 12 +0 = 12 against 13: failure.", rolled);
        Assert.False(_engine.Evaluate("button(panel, 'Roll') !== null").AsBoolean());
    }

    [Theory]
    [InlineData("regenerating")]
    [InlineData("writing")]
    public void No_roll_button_shows_while_the_turn_before_is_regenerated_or_the_dm_writes(string phase)
    {
        var text = Open(Round(phase, Check));

        Assert.DoesNotContain("The DM asks you to roll", text);
        Assert.False(_engine.Evaluate("button(panel, 'Roll') !== null").AsBoolean());
    }

    [Theory]
    [InlineData(", myCharacterDown: true", "Mira is down: out of action until healed", "Down")]
    [InlineData(", myCharacterDead: true", "Mira has died.", "Dead")]
    public void A_character_out_of_action_gets_no_action_box_or_roll_and_its_player_is_told_why(string state, string note, string badge)
    {
        var text = Open(Round("players", Check + state).Replace("acted: false", $"acted: false, {badge.ToLowerInvariant()}: true", StringComparison.Ordinal));

        Assert.Contains(note, text);
        Assert.Contains(badge, text);
        Assert.DoesNotContain("Your turn!", text);
        Assert.DoesNotContain("The DM asks you to roll", text);
        Assert.True(_engine.Evaluate("find(panel.node, (n) => n.tag === 'form').hidden").AsBoolean());
    }

    [Fact]
    public void The_characters_card_shows_each_sheet_and_updates_when_mechanics_apply()
    {
        const string Before = "[{ id: 3, name: 'Mira', player: { id: 2, username: 'bob' }, hp: 10, maxHp: 10, conditions: [], inventory: [], down: false, dead: false }]";
        const string After = "[{ id: 3, name: 'Mira', player: { id: 2, username: 'bob' }, hp: 0, maxHp: 10, conditions: ['poisoned'], inventory: ['rope'], down: true, dead: false }]";

        var before = Run($"answers['GET /api/adventures/1/characters'] = {Before}; globalThis.panel = partyPanel({{ me: {{ id: 2 }} }}, {{ id: 1 }});");
        var after = Run($"answers['GET /api/adventures/1/characters'] = {After}; panel.refreshSoon(); flushTimers();");

        Assert.Contains("Mira", before);
        Assert.Contains("10 / 10", before);
        Assert.DoesNotContain("Down", before);
        Assert.Contains("0 / 10", after);
        Assert.Contains("Down", after);
        Assert.Contains("poisoned", after);
        Assert.Contains("rope", after);
    }
}
