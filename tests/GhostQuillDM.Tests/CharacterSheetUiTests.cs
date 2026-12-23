using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>The character sheet screen in the browser: the real ES modules in Jint with canned API replies.</summary>
public sealed class CharacterSheetUiTests
{
    private const string Browser =
        """
        globalThis.document.documentElement = {};
        const proto = Object.getPrototypeOf(document.createElement('x'));
        proto.addEventListener = () => {};
        for (const name of ['style', 'dataset']) Object.defineProperty(proto, name, { get() { return {}; } });
        globalThis.fetch = async (url) => ({
          status: 200, ok: true, headers: { get: () => 'application/json' },
          json: async () => JSON.parse(url.startsWith('i18n/') ? dictionary : replies[url]),
        });
        """;

    private static string Sheet(bool down)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        engine.SetValue("dictionary", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
        engine.SetValue("replies", new Dictionary<string, string>
        {
            ["/api/adventures/1"] = JsonSerializer.Serialize(new { id = 1, title = "The Sunken Crown", state = "active", role = "player" }),
            ["/api/adventures/1/characters/2"] = JsonSerializer.Serialize(new
            {
                id = 2, name = "Mira", player = new { id = 7, username = "mira" }, status = "playing", hp = down ? 0 : 10, maxHp = 10, down, dead = false,
                attributes = new[] { new { name = "Agility", value = 2 } }, conditions = Array.Empty<string>(), inventory = Array.Empty<string>(),
            }),
        });
        engine.Execute(Browser);
        engine.Modules.Add("harness",
            """
            import { setLanguage } from './js/i18n.js';
            import { characterSheetView } from './js/views/characters.js';
            export const shown = setLanguage('en').then(async () => (await characterSheetView({ me: { id: 7 } }, 1, 2)).html());
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    [Fact]
    public void The_sheet_shows_nothing_for_the_notes_a_living_character_does_not_need()
    {
        var html = Sheet(down: false);

        Assert.Contains(">Mira</h1>", html);
        Assert.DoesNotContain("null", html);
    }

    [Fact]
    public void A_down_characters_player_can_let_it_die_on_the_sheet()
    {
        var html = Sheet(down: true);

        Assert.Contains(">Let my character die</button>", html);
        Assert.DoesNotContain("null", html);
    }
}
