using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The story panel of the feed screen (wwwroot/js/views/feed.js) in the edit window (#10): the real ES module runs in a JavaScript engine
/// with a minimal DOM, is fed feed events as the stream (live or replayed) delivers them, and its visible text is checked. Without a
/// dictionary the panel shows translation keys, so the expected texts are keys.
/// </summary>
public sealed class StoryPanelTests : IDisposable
{
    private const string FakeDom =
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
            this.tag = tag; this.attributes = {}; this.listeners = {}; this.classes = new Set();
            this.hidden = false; this.value = ''; this.disabled = false; this.title = ''; this.dataset = {};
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
          addEventListener(type, listener) { (this.listeners[type] ??= []).push(listener); }
          dispatch(type) { for (const listener of this.listeners[type] ?? []) listener({ preventDefault() {} }); }
          get childElementCount() { return this.childNodes.filter((c) => c instanceof Element).length; }
          closest(selector) {
            for (let n = this; n; n = n.parentNode) if (n instanceof Element && n.classes.has(selector.slice(1))) return n;
            return null;
          }
          scrollIntoView() {}
          focus() {}
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: (tag) => new Element(tag), createTextNode: (data) => new Text(data), body: { scrollHeight: 0 } };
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
    public void An_open_editor_warns_when_a_new_version_arrives_and_can_load_it()
    {
        Story("host", "[['dm_turn', { roundId: 7, round: 1, attempt: 1, text: 'OLD-TEXT', kind: 'generated' }]]",
            "story.setEditWindow({ round: 1, attempt: 1, kind: 'generated' }); button(story, 'story.edit').dispatch('click');");
        var editing = _engine.Evaluate("find(story.node, (n) => n.tag === 'textarea').value").AsString();

        var warned = _engine.Evaluate("""
            story.handle('dm_turn', { roundId: 7, round: 1, attempt: 2, text: 'NEW-TEXT', kind: 'regenerated' });
            visible(story.node)
            """).AsString();
        var draft = _engine.Evaluate("find(story.node, (n) => n.tag === 'textarea').value").AsString();
        var loaded = _engine.Evaluate("button(story, 'story.editLoadNew').dispatch('click'); find(story.node, (n) => n.tag === 'textarea').value").AsString();
        var after = _engine.Evaluate("visible(story.node)").AsString();

        Assert.Equal("OLD-TEXT", editing);
        Assert.Contains("story.editChanged", warned);
        Assert.Equal("OLD-TEXT", draft);
        Assert.Equal("NEW-TEXT", loaded);
        Assert.DoesNotContain("story.editChanged", after);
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
}
