namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>What tests need to run the embedded UI's ES modules in Jint: their folder and a minimal DOM.</summary>
public static class BrowserModules
{
    /// <summary>A stand-in for the browser's DOM, serialized as tags around HTML-escaped text, so any created element shows up.</summary>
    public const string FakeDom =
        """
        class Node {
          constructor() { this.childNodes = []; }
          append(...children) { for (const c of children) this.childNodes.push(c instanceof Node ? c : new Text(String(c))); } // as a browser does, null included
          replaceChildren(...children) { this.childNodes = []; this.append(...children); }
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
          getBoundingClientRect() { return { top: 0, bottom: 1 }; }
          querySelectorAll() { return []; }
          querySelector() { return null; }
          html() {
            const attrs = this.attrs.length ? ' ' + this.attrs.join(' ') : '';
            return `<${this.tag}${attrs}>${this.childNodes.map((c) => c.html()).join('')}</${this.tag}>`;
          }
        }
        globalThis.Node = Node;
        globalThis.queueMicrotask ??= (callback) => { Promise.resolve().then(callback); };
        globalThis.document = { createElement: (tag) => new Element(tag), createTextNode: (data) => new Text(data) };
        globalThis.window = { addEventListener() {}, removeEventListener() {} };
        """;

    /// <summary>The source folder of the embedded web UI.</summary>
    public static string WwwRoot()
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
