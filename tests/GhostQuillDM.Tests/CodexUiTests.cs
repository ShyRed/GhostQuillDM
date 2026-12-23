using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The Codex in the browser (#22): the players' view (no host tools, no pinned marks), the host's view of secrets with its marks and tools, the
/// search and the filter by kind, and model, host and player text always set as text, in German and English. Runs the real ES modules in Jint
/// with canned API replies, as <see cref="ChapterUiTests"/> does.
/// </summary>
public sealed class CodexUiTests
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

    /// <summary>Text that would run as script or markup if any Codex text were set as HTML.</summary>
    private const string Xss = "<img src=x onerror=alert(1)><script>alert(2)</script>";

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
            import { codexSections, codexView, cardForm } from './js/views/codex.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static object CardOf(long id, string name, string kind, string visibility = "public", string status = "active", string[]? pinned = null,
        object[]? notes = null, long? characterId = null) => new
    {
        id, name, kind, aliases = new[] { $"alias {Xss}" }, description = $"About {name} {Xss}", visibility, status, round = 0, origin = "archivist",
        characterId, pinned = pinned ?? [], notes = notes ?? [], version = id + 40,
    };

    private static object Codex(bool host, bool secrets) => new
    {
        adventureId = 7, title = $"The Sunken Crown {Xss}", state = "active", host, canEdit = host, secrets,
        characters = new object[] { new { id = 3, name = $"Mira {Xss}", concept = "Exiled cartographer", appearance = "Ink-stained", status = "playing", down = false, dead = false, player = "bob" } },
        cards = new[]
        {
            CardOf(1, "Jörg", "npc", pinned: ["name", "kind", "aliases", "description", "visibility", "status"],
                notes: [new { round = 0, text = $"He waves {Xss}", visibility = "public", source = "archivist" }, new { round = 1, text = "SECRET-NOTE", visibility = "dm_only", source = "host" }]),
            CardOf(2, "Eldmoor", "place", status: "retired"),
            CardOf(4, "The Crown Quest", "quest"),
            CardOf(5, "Cult of the Tide", "faction", visibility: "dm_only"),
        },
        chapters = new object[] { new { number = 1, firstRound = 0, lastRound = 2, summary = $"CHAPTER-ONE {Xss}", pinned = true } },
        synopsis = new { throughRound = 2, chapters = 1, text = $"SYNOPSIS {Xss}", pinned = false },
        threads = secrets ? new object[] { new { id = 1, title = "The poisoned wine", round = 0, status = "open", note = $"THREAD-NOTE {Xss}" } } : null,
        facts = secrets ? new object[] { new { round = 0, text = $"SECRET-FACT {Xss}", importance = 8 } } : null,
    };

    [Theory]
    [InlineData("en", "Codex: The Sunken Crown", "The story so far", "Chapter 1", "rounds 0–2", "NPCs", "Places", "Quests", "Retired", "Also known as",
        "played by bob")]
    [InlineData("de", "Kodex: The Sunken Crown", "Die Geschichte bisher", "Kapitel 1", "Runden 0–2", "NSCs", "Orte", "Aufträge", "Ausgeschieden",
        "Auch bekannt als", "gespielt von bob")]
    public void Players_read_the_codex_as_text_without_host_tools(string language, string heading, string synopsis, string chapter, string rounds,
        string npcs, string places, string quests, string retired, string aliases, string played)
    {
        var html = Run(language, "return (await codexView({}, 7)).html();",
            new() { ["/api/adventures/7/codex"] = "200 " + Json(Codex(host: false, secrets: false)) });

        foreach (var text in new[] { heading, synopsis, chapter, rounds, npcs, places, quests, retired, aliases, played, "Jörg", "Eldmoor", "The Crown Quest" })
        {
            Assert.Contains(text, html);
        }
        // Every text is text: nothing of it became markup.
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;script&gt;alert(2)&lt;/script&gt;", html);
        Assert.Contains("CHAPTER-ONE &lt;img", html);
        Assert.Contains("He waves &lt;img", html);
        // No host tools, no pinned mark, no switch to the secrets.
        Assert.DoesNotContain("<button", html);
        Assert.DoesNotContain(language == "de" ? "Festgelegt" : "Pinned", html);
        Assert.DoesNotContain(language == "de" ? "Einträge nur für den DM zeigen" : "Show DM-only entries", html);
    }

    [Theory]
    [InlineData("en", "Show DM-only entries", "Stay surprised", "Pinned", "Give back to the Archivist", "Edit", "Add note", "New card")]
    [InlineData("de", "Einträge nur für den DM zeigen", "überraschen", "Festgelegt", "Dem Archivar zurückgeben", "Bearbeiten", "Notiz hinzufügen", "Neue Karte")]
    public void The_host_has_edit_tools_pinned_marks_and_the_switch_to_the_secrets(string language, string show, string surprised, string pinned,
        string unpin, string edit, string note, string newCard)
    {
        var html = Run(language, "return (await codexView({}, 7)).html();",
            new() { ["/api/adventures/7/codex"] = "200 " + Json(Codex(host: true, secrets: false)) });

        Assert.Contains(show, html);
        Assert.Contains(surprised, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(pinned, html);
        Assert.Contains(unpin, html);
        Assert.Contains($">{edit}</button>", html);
        Assert.Contains($">{note}</button>", html);
        Assert.Contains($">{newCard}</button>", html);
        Assert.DoesNotContain("<script", html);
    }

    [Theory]
    [InlineData("en", "DM only", "Threads", "Secret facts", "Open")]
    [InlineData("de", "Nur DM", "Handlungsfäden", "Geheime Fakten", "Offen")]
    public void The_hosts_view_of_secrets_marks_everything_dm_only(string language, string dmOnly, string threads, string facts, string open)
    {
        var html = Run(language, """
            const codex = JSON.parse(replies.codex);
            return el('div', {}, ...codexSections(codex, 'all', '', { edit() {}, note() {}, unpin() {} })).html();
            """, new() { ["codex"] = Json(Codex(host: true, secrets: true)) });

        Assert.Contains("Cult of the Tide", html);
        Assert.Contains($"<span class=\"badge badge-secret\">{dmOnly}</span>", html);
        Assert.Contains("SECRET-NOTE", html);
        Assert.Contains(threads, html);
        Assert.Contains(facts, html);
        Assert.Contains(open, html);
        Assert.Contains("THREAD-NOTE &lt;img", html);
        Assert.Contains("SECRET-FACT &lt;img", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void The_codex_is_filtered_by_kind_and_searched_by_name_alias_description_and_notes()
    {
        var html = Run("en", """
            const codex = JSON.parse(replies.codex);
            const show = (filter, query) => el('div', {}, ...codexSections(codex, filter, query)).html();
            return [show('place', ''), show('all', 'crown quest'), show('all', 'HE WAVES'), show('all', 'nothing like this'), show('characters', ''),
              show('story', 'synopsis')].join('\n---\n');
            """, new() { ["codex"] = Json(Codex(host: false, secrets: false)) });

        var parts = html.Split("\n---\n");
        Assert.Contains("Eldmoor", parts[0]);
        Assert.DoesNotContain("Jörg", parts[0]);
        Assert.DoesNotContain("Chapter 1", parts[0]);
        Assert.Contains("The Crown Quest", parts[1]);
        Assert.DoesNotContain("Eldmoor", parts[1]);
        Assert.Contains("Jörg", parts[2]);
        Assert.DoesNotContain("The Crown Quest", parts[2]);
        Assert.Contains("Nothing in the Codex matches.", parts[3]);
        Assert.Contains("Mira", parts[4]);
        Assert.DoesNotContain("Jörg", parts[4]);
        Assert.Contains("SYNOPSIS", parts[5]);
        Assert.DoesNotContain("CHAPTER-ONE", parts[5]);
    }

    [Theory]
    [InlineData("en", "The Codex fills as the story is played")]
    [InlineData("de", "Der Kodex füllt sich beim Spielen")]
    public void An_empty_codex_says_how_it_fills(string language, string empty)
    {
        var html = Run(language, """
            const codex = { adventureId: 7, title: 'T', state: 'active', host: false, canEdit: false, secrets: false, characters: [], cards: [], chapters: [], synopsis: null };
            return el('div', {}, ...codexSections(codex, 'all', '')).html();
            """);

        Assert.Contains(empty, html);
    }

    [Theory]
    [InlineData("en", "Name", "Kind", "Aliases", "Description", "Who sees it", "Status", "Retired: gone from the story for good")]
    [InlineData("de", "Name", "Art", "Aliasse", "Beschreibung", "Wer es sieht", "Status", "Ausgeschieden: für immer aus der Geschichte")]
    public void The_hosts_card_form_has_every_field(string language, string name, string kind, string aliases, string description, string visibility,
        string status, string retired)
    {
        var html = Run(language, """
            const card = { id: 1, name: 'Jörg', kind: 'npc', aliases: ['the innkeeper', 'Jörgs'], description: 'The innkeeper.', visibility: 'public', status: 'active', pinned: [], notes: [] };
            return [cardForm(card).form.html(), cardForm(null).form.html()].join('\n---\n');
            """);

        var parts = html.Split("\n---\n");
        foreach (var label in new[] { name, kind, aliases, description, visibility, status, retired })
        {
            Assert.Contains(label, parts[0]);
        }
        Assert.Contains("the innkeeper\nJörgs", parts[0]);
        // A new card is active: no status to pick.
        Assert.DoesNotContain(retired, parts[1]);
    }

    [Fact]
    public void The_hosts_tools_send_the_edit_and_the_unpin_to_the_entry_they_belong_to()
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(StoryPanelTests.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("english", File.ReadAllText(Path.Join(i18n, "en.json")));
        engine.SetValue("codexReply", Json(Codex(host: true, secrets: false)));
        engine.Execute("""
            globalThis.document.documentElement = {};
            globalThis.requests = [];
            globalThis.fetch = async (url, init) => {
              if (url.startsWith('i18n/')) return { ok: true, json: async () => JSON.parse(english) };
              requests.push(`${init?.method ?? 'GET'} ${url} ${init?.body ?? ''}`);
              // A saved card is answered with, an unpin's answer is not read.
              const body = init?.method === 'PUT' ? JSON.stringify(JSON.parse(codexReply).cards[0]) : url.includes('/codex/') ? '{}' : codexReply;
              return { status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => JSON.parse(body) };
            };
            globalThis.settle = async () => { for (let i = 0; i < 50; i++) await Promise.resolve(); };
            globalThis.buttons = (node, label, found = []) => {
              if (node.tag === 'button' && node.textContent === label) found.push(node);
              for (const c of node.childNodes ?? []) buttons(c, label, found);
              return found;
            };
            globalThis.named = (node, name) => find(node, (n) => n.attributes?.name === name);
            """);
        engine.Modules.Add("harness", """
            import { setLanguage } from './js/i18n.js';
            import { codexView } from './js/views/codex.js';
            export const done = setLanguage('en').then(async () => {
              const view = await codexView({}, 7);
              // Chapter 1 is pinned: its "Give back" is the first; it is named by its first round, not its number.
              buttons(view, 'Give back to the Archivist')[0].dispatch('click');
              await settle();
              // Jörg's card: the third "Edit" (after the synopsis's and the chapter's); the whole card is sent.
              buttons(view, 'Edit')[2].dispatch('click');
              named(view, 'name').value = 'Jörg Ashford';
              named(view, 'kind').value = 'npc';
              named(view, 'aliases').value = 'Jörg\n  the innkeeper  \n';
              named(view, 'description').value = 'The host says so.';
              named(view, 'visibility').value = 'public';
              named(view, 'status').value = 'retired';
              find(view, (n) => n.tag === 'form').dispatch('submit');
              await settle();
              return requests.join('\n');
            });
            """);
        var sent = engine.Modules.Import("harness").Get("done").UnwrapIfPromise().AsString().Split('\n');

        Assert.Equal("GET /api/adventures/7/codex ", sent[0]);
        Assert.Equal("POST /api/adventures/7/codex/chapters/0/unpin ", sent[1]);
        Assert.Equal("GET /api/adventures/7/codex ", sent[2]);
        Assert.Equal("""PUT /api/adventures/7/codex/cards/1 {"name":"Jörg Ashford","kind":"npc","aliases":["Jörg","the innkeeper"],"description":"The host says so.","visibility":"public","status":"retired","version":41}""",
            sent[4]);
        // Before the save the Codex is asked for the card as it is now, and after it for all of it.
        Assert.Equal(("GET /api/adventures/7/codex ", "GET /api/adventures/7/codex "), (sent[3], sent[5]));
    }
}
