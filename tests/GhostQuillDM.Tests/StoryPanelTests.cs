using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The story panel of the feed screen (wwwroot/js/views/feed.js) in the edit window (#10): the real ES module runs in a JavaScript engine
/// with a minimal DOM, is fed feed events as the stream (live or replayed) delivers them, and its visible text is checked. Without a
/// dictionary the panel shows translation keys, so the expected texts are keys.
/// </summary>
public sealed class StoryPanelTests : IDisposable
{
    internal const string FakeDom =
        """
        class Node {
          constructor() { this.childNodes = []; this.parentNode = null; }
          append(...children) {
            for (const c of children) {
              const node = typeof c === 'string' ? new Text(c) : c;
              node.parentNode = this;
              this.childNodes.push(node);
            }
          }
          replaceChildren(...children) { this.childNodes = []; this.append(...children); }
          prepend(...children) { for (const c of children) c.remove(); const rest = this.childNodes; this.childNodes = []; this.append(...children); this.childNodes.push(...rest); }
          contains(node) { for (let n = node; n; n = n.parentNode) if (n === this) return true; return false; }
          remove() {
            if (!this.parentNode) return;
            this.parentNode.childNodes = this.parentNode.childNodes.filter((c) => c !== this);
            this.parentNode = null;
          }
          get textContent() { return this.childNodes.map((c) => c.textContent).join(''); }
          set textContent(value) { this.childNodes = []; if (value !== '') this.append(String(value)); }
        }
        class Text extends Node {
          constructor(data) { super(); this.data = data; }
          get textContent() { return this.data; }
          set textContent(value) { this.data = String(value); }
        }
        class Element extends Node {
          constructor(tag) {
            super();
            this.tagName = tag.toUpperCase();
            this.tag = tag; this.attributes = {}; this.listeners = {}; this.classes = new Set();
            this.hidden = false; this.value = ''; this.disabled = false; this.title = ''; this.dataset = {}; this.style = {};
          }
          set className(value) { this.classes = new Set(String(value).split(/\s+/).filter(Boolean)); }
          get className() { return [...this.classes].join(' '); }
          get classList() {
            const c = this.classes;
            return {
              add: (x) => c.add(x),
              remove: (x) => c.delete(x),
              contains: (x) => c.has(x),
              toggle: (x, force) => { const on = force === undefined ? !c.has(x) : force; if (on) c.add(x); else c.delete(x); return on; },
            };
          }
          setAttribute(name, value) { this.attributes[name] = value; if (name === 'hidden') this.hidden = true; if (name === 'id') this.id = value; }
          getAttribute(name) { return this.attributes[name]; }
          removeAttribute(name) { delete this.attributes[name]; }
          getClientRects() { return this.hidden ? [] : [this.getBoundingClientRect()]; }
          getBoundingClientRect() { return { top: 0, bottom: 0, height: 0 }; }
          addEventListener(type, listener) { (this.listeners[type] ??= []).push(listener); }
          dispatch(type) { for (const listener of this.listeners[type] ?? []) listener({ preventDefault() {} }); }
          get parentElement() { return this.parentNode instanceof Element ? this.parentNode : null; }
          get childElementCount() { return this.childNodes.filter((c) => c instanceof Element).length; }
          closest(selector) {
            for (let n = this; n; n = n.parentNode) if (n instanceof Element && n.classes.has(selector.slice(1))) return n;
            return null;
          }
          scrollIntoView() {}
          focus() {}
        }
        globalThis.Node = Node;
        globalThis.getComputedStyle = () => ({ position: 'static' });
        globalThis.document = { createElement: (tag) => new Element(tag), createTextNode: (data) => new Text(data) };
        document.documentElement = new Element('html');
        document.body = new Element('body');
        globalThis.window = { innerHeight: 0, scrollY: 0 };
        globalThis.requestAnimationFrame = (callback) => { callback(); return 1; };
        globalThis.cancelAnimationFrame = () => {};
        globalThis.Intl = { DateTimeFormat: class { format() { return 'now'; } } };
        globalThis.fetch = async () => ({ status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => ({}) });

        // What a user sees: the text of elements that are not hidden, without form fields' values.
        globalThis.visible = (node) => node instanceof Text ? node.data
          : node.hidden || node.tag === 'textarea' ? '' : node.childNodes.map(visible).join(' ');
        globalThis.find = (node, test) => {
          if (node instanceof Element && test(node)) return node;
          for (const c of node.childNodes) { const found = find(c, test); if (found) return found; }
          return null;
        };
        globalThis.button = (story, label) => find(story.node, (n) => n.tag === 'button' && n.textContent === label);
        """;

    private readonly Engine _engine = new(options => options.EnableModules(WwwRoot()));

    public StoryPanelTests()
    {
        _engine.Execute(FakeDom);
        _engine.Modules.Add("harness", "import { storyPanel } from './js/views/feed.js'; globalThis.storyPanel = storyPanel;");
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    /// <summary>Opens a story for the given role, feeds it the events (JavaScript array of [type, data]) and returns its visible text.</summary>
    private string Story(string role, string events, string then = "")
    {
        _engine.Execute($$"""
            globalThis.story = storyPanel({ id: 1, role: '{{role}}', state: 'active' });
            for (const [type, data] of {{events}}) story.handle(type, data);
            {{then}}
            """);
        return _engine.Evaluate("visible(story.node)").AsString();
    }

    [Fact]
    public void A_failed_rewrite_is_no_longer_mentioned_once_the_turn_is_final()
    {
        const string failed = "['dm_turn_failed', { roundId: 7, round: 1, attempt: 2, error: 'timeout', regeneration: true, at: '2026-12-20T10:02:00Z' }],";
        Assert.Contains("story.regenerateFailedHost", Story("host", $"[{Written}{failed}]"));

        var final = Story("host", $"[{Written}{failed}['dm_turn_final', {{ roundId: 7, round: 1, attempt: 1, at: '2026-12-20T10:03:00Z' }}]]");

        Assert.DoesNotContain("story.regenerateFailedHost", final);
        Assert.Contains("GOOD-VERSION", final);
        Assert.Equal("null", _engine.Evaluate("String(button(story, 'story.retry'))").AsString());
    }

    private const string Written =
        """
        ['dm_turn', { roundId: 7, round: 1, attempt: 1, text: 'GOOD-VERSION', kind: 'generated', at: '2026-12-20T10:00:00Z' }],
        ['dm_turn_regenerating', { roundId: 7, round: 1, attempt: 2, at: '2026-12-20T10:01:00Z' }],
        """;

    private const string Finished =
        """
        ['dm_turn_final', { roundId: 7, round: 1, attempt: 1, at: '2026-12-20T10:02:00Z' }],
        ['adventure_state', { state: 'finished', at: '2026-12-20T10:02:00Z' }],
        """;

    private const string Dropped =
        "['dm_turn_failed', { roundId: 7, round: 1, attempt: 2, error: 'adventure_finished', regeneration: true, at: '2026-12-20T10:02:00Z' }],";

    [Theory]
    [InlineData(Dropped)]
    [InlineData("")]
    public void A_replayed_finish_during_a_regeneration_shows_the_good_version_final_without_a_rewriting_note(string dropped)
    {
        var text = Story("player", $"[{Written}{dropped}{Finished}]");

        Assert.Contains("GOOD-VERSION", text);
        Assert.DoesNotContain("story.regenerating", text);
        Assert.Contains("story.window.final", text);
    }

    [Fact]
    public void A_live_finish_during_a_regeneration_drops_its_streamed_text_and_shows_the_good_version_again()
    {
        var text = Story("host",
            $"[{Written}['dm_turn_delta', {{ roundId: 7, round: 1, attempt: 2, text: 'HALF-WRITTEN' }}], {Dropped}{Finished}]");

        Assert.Contains("GOOD-VERSION", text);
        Assert.DoesNotContain("HALF-WRITTEN", text);
        Assert.DoesNotContain("story.regenerating", text);
        Assert.DoesNotContain("story.regenerateFailedHost", text);
    }

    [Fact]
    public void A_failed_regeneration_shows_the_good_version_again_and_tells_the_host_why()
    {
        var text = Story("host",
            $"[{Written}['dm_turn_failed', {{ roundId: 7, round: 1, attempt: 2, error: 'timeout', regeneration: true, at: '2026-12-20T10:02:00Z' }}]]",
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' });");

        Assert.Contains("GOOD-VERSION", text);
        Assert.Contains("story.regenerateFailedHost", text);
        Assert.Contains("story.window.open", text);
        Assert.True(_engine.Evaluate("button(story, 'story.regenerate') !== null").AsBoolean());
    }

    [Fact]
    public void Until_the_round_says_whether_the_window_is_open_the_latest_turn_shows_neither_open_nor_final()
    {
        var before = Story("host", "[['dm_turn', { roundId: 7, round: 1, attempt: 1, text: 'TURN', kind: 'generated' }]]");
        var open = _engine.Evaluate("story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' }); visible(story.node)").AsString();
        var final = _engine.Evaluate("story.setEditWindow(null); visible(story.node)").AsString();

        Assert.DoesNotContain("story.window.", before);
        Assert.Contains("story.window.open", open);
        Assert.Contains("story.edit", open);
        Assert.Contains("story.window.final", final);
        Assert.DoesNotContain("story.edit", final);
    }

    [Fact]
    public void An_open_editor_says_when_a_new_version_arrives_and_follows_it_while_nothing_is_typed()
    {
        Story("host", "[['dm_turn', { roundId: 7, round: 1, attempt: 1, text: 'OLD-TEXT', kind: 'generated' }]]",
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' }); button(story, 'story.edit').dispatch('click');");
        var editing = _engine.Evaluate("find(story.node, (n) => n.tag === 'textarea').value").AsString();

        string Arrives(int attempt, string text) => _engine.Evaluate($$"""
            story.handle('dm_turn', { roundId: 7, round: 1, attempt: {{attempt}}, text: '{{text}}', kind: 'regenerated' });
            story.setEditWindow({ round: 1, attempt: {{attempt}}, kind: 'regenerated', mechanics: '[[hp: Mira | -{{attempt}}]]' });
            visible(story.node)
            """).AsString();
        var untouched = Arrives(2, "NEW-TEXT");
        var followed = _engine.Evaluate("find(story.node, (n) => n.tag === 'textarea').value").AsString();
        _engine.Execute("globalThis.setTimeout = () => 0; const box = find(story.node, (n) => n.tag === 'textarea'); box.value = 'TYPED';");
        var told = Arrives(3, "NEWER-TEXT");
        var typed = _engine.Evaluate("find(story.node, (n) => n.tag === 'textarea').value").AsString();

        Assert.Equal("OLD-TEXT", editing);
        Assert.DoesNotContain("draft.turnNewer", untouched);
        Assert.Equal("NEW-TEXT\n\n[[hp: Mira | -2]]", followed);
        Assert.Contains("draft.turnNewer", told);
        Assert.Contains("NEWER-TEXT", told);
        Assert.Equal("TYPED", typed);
    }

    private const string Started =
        """
        ['dm_turn_started', { roundId: 8, round: 2, attempt: 1, forced: false, actions: [], at: '2026-12-20T10:00:00Z' }],
        ['dm_turn_delta', { roundId: 8, round: 2, attempt: 1, text: 'PARTIAL-TEXT' }],
        ['dm_turn_retrying', { roundId: 8, round: 2, attempt: 2, failedAttempt: 1, error: 'timeout', regeneration: false, at: '2026-12-20T10:01:00Z' }],
        """;

    [Fact]
    public void When_the_dm_retries_by_itself_the_partial_text_disappears_and_the_retry_streams_in_its_place()
    {
        var restarting = Story("player", $"[{Started}]");
        var streaming = _engine.Evaluate("""
            story.handle('dm_turn_delta', { roundId: 8, round: 2, attempt: 1, text: ' LATE-PIECE' });
            story.handle('dm_turn_delta', { roundId: 8, round: 2, attempt: 2, text: 'FRESH-TEXT' });
            visible(story.node)
            """).AsString();
        var done = _engine.Evaluate("""
            story.handle('dm_turn', { roundId: 8, round: 2, attempt: 2, text: 'FRESH-TEXT done.', kind: 'generated', autoRetry: true });
            visible(story.node)
            """).AsString();

        Assert.Contains("story.retrying", restarting);
        Assert.DoesNotContain("PARTIAL-TEXT", restarting);
        Assert.Contains("FRESH-TEXT", streaming);
        Assert.DoesNotContain("LATE-PIECE", streaming);
        Assert.DoesNotContain("story.retrying", streaming);
        Assert.Contains("FRESH-TEXT done.", done);
        Assert.Contains("story.kind.retried", done);
    }

    [Theory]
    [InlineData("player", "story.lostInThoughtPlayer")]
    [InlineData("host", "story.lostInThoughtHost")]
    public void A_turn_that_fails_again_leaves_the_dm_lost_in_thought_without_its_partial_text(string role, string hint)
    {
        var text = Story(role, $$"""
            [{{Started}}
             ['dm_turn_delta', { roundId: 8, round: 2, attempt: 2, text: 'SECOND-PARTIAL' }],
             ['dm_turn_failed', { roundId: 8, round: 2, attempt: 2, error: 'timeout', regeneration: false, autoRetry: true, at: '2026-12-20T10:02:00Z' }]]
            """);

        Assert.Contains("story.lostInThought", text);
        Assert.Contains(hint, text);
        Assert.DoesNotContain("PARTIAL", text);
        Assert.DoesNotContain("story.retrying", text);
    }

    [Fact]
    public void Once_the_host_has_the_dm_try_again_the_round_no_longer_says_that_it_failed()
    {
        const string failed = """
            ['dm_turn_started', { roundId: 8, round: 2, attempt: 1, forced: false, actions: [], at: '2026-12-20T10:00:00Z' }],
            ['dm_turn_failed', { roundId: 8, round: 2, attempt: 1, error: 'timeout', regeneration: false, autoRetry: false, at: '2026-12-20T10:02:00Z' }],
            """;
        Assert.Contains("story.lostInThought", Story("host", $"[{failed}]"));

        var again = Story("host", $"[{failed}['dm_turn_started', {{ roundId: 8, round: 2, attempt: 2, forced: true, actions: [], at: '2026-12-20T10:03:00Z' }}]]");

        Assert.DoesNotContain("story.lostInThought", again);
    }

    [Theory]
    [InlineData("player", null)]
    [InlineData("host", "story.lostInThoughtHost")]
    public void A_failure_that_was_not_retried_tells_players_only_that_the_dm_is_lost_in_thought(string role, string? hint)
    {
        var text = Story(role, """
            [['dm_turn_started', { roundId: 8, round: 2, attempt: 1, forced: false, actions: [], at: '2026-12-20T10:00:00Z' }],
             ['dm_turn_failed', { roundId: 8, round: 2, attempt: 1, error: 'context_too_small', regeneration: false, autoRetry: false, at: '2026-12-20T10:02:00Z' }]]
            """);

        Assert.Contains("story.lostInThought", text);
        Assert.DoesNotContain("story.lostInThoughtPlayer", text);
        if (hint is not null)
        {
            Assert.Contains(hint, text);
        }
    }

    [Theory]
    [InlineData("host", true)]
    [InlineData("player", false)]
    public void A_regeneration_retried_by_itself_keeps_the_good_version_and_after_a_second_failure_only_the_host_can_retry(string role, bool retry)
    {
        var retrying = Story(role, $$"""
            [{{Written}}
             ['dm_turn_delta', { roundId: 7, round: 1, attempt: 2, text: 'HALF-REWRITE' }],
             ['dm_turn_retrying', { roundId: 7, round: 1, attempt: 3, failedAttempt: 2, error: 'http_error', regeneration: true, at: '2026-12-20T10:01:30Z' }]]
            """, "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' });");
        var failed = _engine.Evaluate("""
            story.handle('dm_turn_failed', { roundId: 7, round: 1, attempt: 3, error: 'http_error', regeneration: true, at: '2026-12-20T10:02:00Z' });
            visible(story.node)
            """).AsString();

        Assert.Contains("GOOD-VERSION", retrying);
        Assert.DoesNotContain("HALF-REWRITE", retrying);
        Assert.Contains("story.retrying", retrying);
        Assert.Contains("GOOD-VERSION", failed);
        Assert.Contains(retry ? "story.regenerateFailedHost" : "story.regenerateFailedPlayer", failed);
        Assert.Equal(retry, _engine.Evaluate("button(story, 'story.retry') !== null").AsBoolean());
    }

    [Fact]
    public void The_retry_of_a_failed_regeneration_follows_the_adventure_state_and_the_edit_window()
    {
        Story("host",
            $"[{Written}['dm_turn_failed', {{ roundId: 7, round: 1, attempt: 2, error: 'timeout', regeneration: true, autoRetry: true, at: '2026-12-20T10:02:00Z' }}]]",
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' });");
        bool HasRetry() => _engine.Evaluate("button(story, 'story.retry') !== null").AsBoolean();

        var active = HasRetry();
        _engine.Execute("story.handle('adventure_state', { state: 'paused', at: '2026-12-20T10:03:00Z' });");
        var paused = HasRetry();
        _engine.Execute("story.handle('adventure_state', { state: 'active', at: '2026-12-20T10:04:00Z' });");
        var resumed = HasRetry();
        _engine.Execute("story.handle('dm_turn_final', { roundId: 7, round: 1, attempt: 1, at: '2026-12-20T10:05:00Z' }); story.setEditWindow(null);");
        var final = HasRetry();

        Assert.Equal((true, false, true, false), (active, paused, resumed, final));
    }

    private const string RevealedThenRetrying =
        """
        ['dm_turn_started', { roundId: 9, round: 3, attempt: 1, forced: false, at: '2026-12-20T10:00:00Z',
          actions: [{ characterId: 1, characterName: 'Mira', holdingBack: false, text: 'MIRA-ACTS', condensed: false }] }],
        """;

    private const string RetryingEvent =
        "['dm_turn_retrying', { roundId: 9, round: 3, attempt: 2, failedAttempt: 1, error: 'timeout', regeneration: false, at: '2026-12-20T10:01:00Z' }],";

    private const string DroppedRetry =
        "['dm_turn_failed', { roundId: 9, round: 3, attempt: 2, error: 'adventure_finished', regeneration: false, autoRetry: true, at: '2026-12-20T10:02:00Z' }],";

    [Theory]
    [InlineData("player", true, true)]
    [InlineData("host", true, true)]
    [InlineData("player", false, true)]
    [InlineData("player", true, false)]
    [InlineData("host", false, false)]
    public void A_finish_during_an_automatic_retry_leaves_the_revealed_actions_without_a_starting_over_note(string role, bool live, bool dropped)
    {
        // Live: the failed attempt streamed text first. Replay: no live text, only the persisted events. Dropped: the finish's explicit event.
        var delta = live ? "['dm_turn_delta', { roundId: 9, round: 3, attempt: 1, text: 'PARTIAL-TEXT' }]," : "";
        var text = Story(role, $$"""
            [{{RevealedThenRetrying}}{{delta}}{{RetryingEvent}}{{(dropped ? DroppedRetry : "")}}
             ['adventure_state', { state: 'finished', at: '2026-12-20T10:02:00Z' }]]
            """);

        Assert.Contains("MIRA-ACTS", text);
        Assert.DoesNotContain("story.retrying", text);
        Assert.DoesNotContain("PARTIAL-TEXT", text);
        Assert.DoesNotContain("story.lostInThought", text);
        Assert.Contains("story.state.finished", text);
    }

    /// <summary>The source folder of the embedded web UI.</summary>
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

    [Fact]
    public void The_rounds_rolls_show_with_its_actions_and_a_final_turns_changes_under_it()
    {
        var text = Story("player", """
            [['dm_turn_started', { roundId: 8, round: 2, attempt: 1, forced: false, actions: [], at: '2026-12-20T10:00:00Z', checks: [
               { characterId: 3, characterName: 'Mira', attribute: 'Agility', difficulty: 13, roll: { die: 12, modifier: 2, total: 14, success: true } },
               { characterId: 4, characterName: 'Corin', attribute: 'Wits', difficulty: 15 }] }],
             ['dm_turn', { roundId: 8, round: 2, attempt: 1, text: 'MIRA LEAPS', kind: 'generated' }],
             ['mechanics_applied', { roundId: 8, round: 2, at: '2026-12-20T10:05:00Z', changes: [
               { characterId: 3, characterName: 'Mira', kind: 'hp', amount: -10, hp: 0, maxHp: 10, down: true, dead: false },
               { characterId: 3, characterName: 'Mira', kind: 'item+', text: 'rope', hp: 0, maxHp: 10, down: true, dead: false }] }]]
            """);

        Assert.Contains("story.checks.success", text);
        Assert.Contains("story.checks.unrolled", text);
        Assert.Contains("MIRA LEAPS", text);
        Assert.Contains("story.mechanics.hpLost story.mechanics.down", text);
        Assert.Contains("story.mechanics.itemGained", text);
    }

    [Theory]
    [InlineData("host", true)]
    [InlineData("player", false)]
    public void Only_the_host_sees_the_open_turns_tag_lines_and_edits_them_with_its_text(string role, bool sees)
    {
        Story(role, "[['dm_turn', { roundId: 7, round: 1, attempt: 1, text: 'TURN', kind: 'generated' }]]",
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated', mechanics: '[[hp: Mira | -3]]', mechanicsError: 'mechanics_unreadable' });");

        var withoutError = _engine.Evaluate(
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated', mechanics: '[[item+: Mira | rope]]' }); visible(story.node)").AsString();
        Assert.Equal(sees, withoutError.Contains("[[item+: Mira | rope]]", StringComparison.Ordinal));
        Assert.DoesNotContain("story.hostMechanics.unreadable", withoutError);
        _engine.Execute("story.setEditWindow({ round: 1, attempt: 1, kind: 'generated', mechanics: '[[hp: Mira | -3]]', mechanicsError: 'mechanics_unreadable', unresolved: '[[hp: Zed | -1]]' });");
        var text = _engine.Evaluate("visible(story.node)").AsString();
        Assert.Equal(sees, text.Contains("story.hostMechanics.unresolved.one [[hp: Zed | -1]]", StringComparison.Ordinal));
        Assert.Equal(sees, text.Contains("story.hostMechanics.hint.one", StringComparison.Ordinal));
        var several = _engine.Evaluate("story.setEditWindow({ round: 1, attempt: 1, kind: 'generated', mechanics: '[[hp: Mira | -3]]\\n[[hp: Mira | -1]]' }); visible(story.node)").AsString();
        Assert.Equal(sees, several.Contains("story.hostMechanics.hint", StringComparison.Ordinal));
        Assert.DoesNotContain("story.hostMechanics.hint.one", several);
        _engine.Execute("story.setEditWindow({ round: 1, attempt: 1, kind: 'generated', mechanics: '[[hp: Mira | -3]]', mechanicsError: 'mechanics_unreadable', unresolved: '[[hp: Zed | -1]]' });");
        Assert.Equal(sees, text.Contains("[[hp: Mira | -3]]", StringComparison.Ordinal));
        Assert.Equal(sees, text.Contains("story.hostMechanics.unreadable", StringComparison.Ordinal));
        if (sees)
        {
            var editing = _engine.Evaluate("button(story, 'story.edit').dispatch('click'); find(story.node, (n) => n.tag === 'textarea').value").AsString();
            Assert.Equal("TURN\n\n[[hp: Mira | -3]]", editing);
        }
    }

    [Fact]
    public void The_hosts_codex_edits_are_lines_in_the_story_that_name_only_what_is_public()
    {
        var text = Story("player", """
            [
              ['codex_changed', { entry: 'card', name: 'Jörg', at: '2026-12-20T10:00:00Z' }],
              ['codex_changed', { entry: 'chapter', firstRound: 3, lastRound: 5, at: '2026-12-20T10:01:00Z' }],
              ['codex_changed', { entry: 'synopsis', at: '2026-12-20T10:02:00Z' }],
              ['codex_changed', { at: '2026-12-20T10:03:00Z' }],
            ]
            """);

        Assert.Contains("story.codexCard", text);
        Assert.Contains("story.codexChapter", text);
        Assert.Contains("story.codexSynopsis", text);
        Assert.Contains("story.codexChanged", text);
    }
}
