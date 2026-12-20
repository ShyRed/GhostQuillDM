using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The browser's renderer for DM turns (wwwroot/js/markdown.js): a sanitized Markdown subset of bold, italic, lists and quotes; raw
/// HTML and images are never rendered (spec §8). Runs the real ES module in a JavaScript engine, with a minimal DOM that records
/// which elements and text nodes the renderer creates.
/// </summary>
public sealed class MarkdownTests
{
    /// <summary>A stand-in for the browser's DOM, serialized as tags around HTML-escaped text, so any created element shows up.</summary>
    private const string FakeDom =
        """
        class Node {
          constructor() { this.childNodes = []; }
          append(...children) { for (const c of children) this.childNodes.push(typeof c === 'string' ? new Text(c) : c); }
        }
        class Text extends Node {
          constructor(data) { super(); this.data = data; }
          html() { return this.data.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;'); }
        }
        class Element extends Node {
          constructor(tag) { super(); this.tag = tag; this.attrs = []; }
          set className(value) { this.attrs.push(`class="${value}"`); }
          setAttribute(name, value) { this.attrs.push(`${name}="${value}"`); }
          addEventListener() { throw new Error('no handlers expected'); }
          html() {
            const attrs = this.attrs.length ? ' ' + this.attrs.join(' ') : '';
            return `<${this.tag}${attrs}>${this.childNodes.map((c) => c.html()).join('')}</${this.tag}>`;
          }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: (tag) => new Element(tag), createTextNode: (data) => new Text(data) };
        """;

    private static string Render(string markdown)
    {
        using var engine = new Engine(options => options.EnableModules(WwwRoot()));
        engine.Execute(FakeDom);
        engine.SetValue("input", markdown);
        engine.Modules.Add("harness", "import { renderMarkdown } from './js/markdown.js'; export const html = renderMarkdown(input).html();");
        return engine.Modules.Import("harness").Get("html").AsString();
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
    public void Script_tags_and_raw_html_stay_literal_text()
    {
        var html = Render("Hello <script>alert('x')</script> and <b onclick=\"steal()\">bold</b>");

        Assert.Equal("""<div class="md"><p>Hello &lt;script&gt;alert('x')&lt;/script&gt; and &lt;b onclick="steal()"&gt;bold&lt;/b&gt;</p></div>""", html);
    }

    [Fact]
    public void Images_and_links_are_never_rendered()
    {
        var html = Render("![a map](http://evil.example/x.png) <img src=x onerror=alert(1)> [click](javascript:alert(1))");

        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<a", html);
        Assert.Equal("""<div class="md"><p>![a map](http://evil.example/x.png) &lt;img src=x onerror=alert(1)&gt; [click](javascript:alert(1))</p></div>""", html);
    }

    [Fact]
    public void Bold_italic_lists_and_quotes_are_rendered()
    {
        var html = Render("The **tide** turns, *slowly*, __very__ _slowly_.\nA second line.\n\n- one\n- **two**\n\n1. first\n2) second\n\n> \"Who goes there?\"\n> the guard *asks*.");

        Assert.Equal(
            """<div class="md"><p>The <strong>tide</strong> turns, <em>slowly</em>, <strong>very</strong> <em>slowly</em>.<br></br>A second line.</p>"""
            + """<ul><li>one</li><li><strong>two</strong></li></ul><ol><li>first</li><li>second</li></ol>"""
            + """<blockquote><p>"Who goes there?"<br></br>the guard <em>asks</em>.</p></blockquote></div>""",
            html);
    }

    [Theory]
    [InlineData("snake_case_name stays", "<p>snake_case_name stays</p>")]
    [InlineData("2 * 3 * 4", "<p>2 * 3 * 4</p>")]
    [InlineData("**unclosed bold", "<p>**unclosed bold</p>")]
    [InlineData("*a **b** c*", "<p><em>a <strong>b</strong> c</em></p>")]
    [InlineData("# Heading", "<p># Heading</p>")]
    public void Anything_outside_the_subset_or_unfinished_stays_as_written(string markdown, string expected)
    {
        Assert.Equal($"""<div class="md">{expected}</div>""", Render(markdown));
    }

    [Fact]
    public void Quotes_nest_at_most_eight_deep_however_deep_the_text_goes()
    {
        var html = Render(string.Concat(Enumerable.Repeat("> ", 5000)) + "deep");

        Assert.Equal(8, html.Split("<blockquote>").Length - 1);
        Assert.Contains("deep", html);
    }

    [Theory]
    [InlineData("*x ")]
    [InlineData("**x ")]
    [InlineData("_x ")]
    public void Long_text_full_of_unclosed_emphasis_renders_quickly(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 40_000 / piece.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var html = Render(text);

        // Linear parsing takes well under a second here; the quadratic search it replaced took 4 s on half this input.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.DoesNotContain("<em>", html);
        Assert.DoesNotContain("<strong>", html);
    }
}
