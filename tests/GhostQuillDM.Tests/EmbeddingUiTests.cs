using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The providers page's embeddings test result (#24) in the browser, German and English: what worked (dimension, model, latency by the browser's
/// <c>Intl</c>), a dimension mismatch, a substituted model and a failed call. Runs the real ES modules in Jint with the real dictionaries.
/// </summary>
public sealed class EmbeddingUiTests
{
    private static string Run(string language, string answer)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("dictionaries", new Dictionary<string, string>
        {
            ["de"] = File.ReadAllText(Path.Join(i18n, "de.json")),
            ["en"] = File.ReadAllText(Path.Join(i18n, "en.json")),
        });
        engine.Execute("""
            globalThis.Intl = { NumberFormat: class { constructor(locale) { this.locale = locale; } format(n) { return `[${this.locale}:${n}]`; } } };
            globalThis.document.documentElement = {};
            globalThis.fetch = async (url) => ({ ok: true, json: async () => JSON.parse(dictionaries[url.includes('/de.') ? 'de' : 'en']) });
            """);
        engine.SetValue("lang", language);
        engine.Modules.Add("harness",
            $$"""
            import { setLanguage } from './js/i18n.js';
            import { embeddingTestResult } from './js/views/providers.js';
            export const shown = setLanguage(lang).then(() => embeddingTestResult({{answer}}).html());
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    [Theory]
    [InlineData("en", "Works: nomic-embed answered with a vector of [en:768] dimensions in [en:42] ms.")]
    [InlineData("de", "Funktioniert: nomic-embed hat in [de:42] ms mit einem Vektor aus [de:768] Dimensionen geantwortet.")]
    public void A_working_endpoint_shows_its_dimension_model_and_latency(string language, string expected) =>
        Assert.Contains(expected, Run(language,
            "{ requestedModel: 'nomic-embed', configuredDimension: 768, dimension: 768, answeringModel: 'nomic-embed', modelSubstituted: false, latencyMs: 42 }"));

    [Theory]
    [InlineData("en", "The server sends vectors of [en:768] dimensions, not [en:512]")]
    [InlineData("de", "Der Server schickt Vektoren mit [de:768] Dimensionen, nicht [de:512]")]
    public void A_dimension_mismatch_names_both_dimensions(string language, string expected)
    {
        var shown = Run(language, "{ requestedModel: 'nomic-embed', configuredDimension: 512, dimension: 768, answeringModel: 'nomic-embed', "
            + "error: 'embedding_dimension_mismatch', latencyMs: 9 }");
        Assert.Contains(expected, shown);
        Assert.Contains("msg-error", shown);
    }

    [Theory]
    [InlineData("en", "the server answered with the model other-embed, not nomic-embed")]
    [InlineData("de", "other-embed")]
    public void A_substituted_model_is_warned_about(string language, string expected)
    {
        var shown = Run(language, "{ requestedModel: 'nomic-embed', configuredDimension: 768, dimension: 768, answeringModel: 'other-embed', "
            + "modelSubstituted: true, error: 'embedding_model_substituted', latencyMs: 9 }");
        Assert.Contains(expected, shown, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("msg-error", shown);
    }

    [Theory]
    [InlineData("en", "This provider has no embedding model.")]
    [InlineData("de", "Dieser Anbieter hat kein Embedding-Modell.")]
    public void A_failed_test_says_why_in_the_ui_language(string language, string expected) =>
        Assert.Contains(expected, Run(language, "{ error: 'embeddings_not_configured' }"));
}

/// <summary>
/// The providers page's form drives the embeddings endpoint (#24's first acceptance criterion): filled in as an admin would, it sends the
/// endpoint's fields in the provider's body; opened for a provider that has one, it shows them and sends them back unchanged. Runs the real ES
/// modules in Jint with a DOM that keeps handlers and values, and a <c>fetch</c> that records the requests.
/// </summary>
public sealed class ProviderFormUiTests
{
    private const string Browser =
        """
        globalThis.Intl = {
          NumberFormat: class { constructor(locale) { this.locale = locale; } format(n) { return `[${this.locale}:${n}]`; } },
          DateTimeFormat: class { constructor(locale) { this.locale = locale; } format(d) { return `[${this.locale}-date]`; } },
        };
        globalThis.document.documentElement = {};
        const proto = Object.getPrototypeOf(document.createElement('x'));
        proto.addEventListener = function (type, handler) { (this.handlers ??= {})[type] = handler; };
        proto.focus = () => {};
        const attr = (node, name) => {
          const found = (node.attrs ?? []).find((a) => a.startsWith(`${name}="`));
          return found === undefined ? undefined : found.slice(name.length + 2, -1);
        };
        Object.defineProperty(proto, 'value', {
          get() {
            if (this._value !== undefined) return this._value;
            if (this.tag === 'select') {
              const options = this.childNodes.filter((c) => c.tag === 'option');
              const chosen = options.find((o) => o.attrs.includes('selected=""')) ?? options[0];
              return chosen ? attr(chosen, 'value') : '';
            }
            return attr(this, 'value') ?? '';
          },
          set(v) { this._value = String(v); },
        });
        Object.defineProperty(proto, 'checked', { get() { return this._checked ?? false; }, set(v) { this._checked = v; } });
        globalThis.findNode = (node, test) => {
          if (test(node)) return node;
          for (const child of node.childNodes ?? []) { const found = findNode(child, test); if (found) return found; }
          return null;
        };
        globalThis.byName = (root, name) => findNode(root, (n) => attr(n, 'name') === name);
        globalThis.button = (root, text) => findNode(root, (n) => n.tag === 'button' && n.childNodes.some((c) => c.data === text));
        globalThis.sent = [];
        globalThis.fetch = async (url, init) => {
          if (url.startsWith('i18n/')) return { ok: true, json: async () => JSON.parse(dictionaries[url.includes('/de.') ? 'de' : 'en']) };
          if (init?.method && init.method !== 'GET') sent.push({ method: init.method, url, body: JSON.parse(init.body ?? 'null') });
          const reply = replies[url] ?? '500';
          const [status, body] = [Number(reply.slice(0, 3)), reply.slice(4)];
          return { status, ok: status < 400, headers: { get: () => body ? 'application/json' : 'text/plain' }, json: async () => JSON.parse(body) };
        };
        """;

    private static string Run(string language, string script, Dictionary<string, string> replies)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("dictionaries", new Dictionary<string, string>
        {
            ["de"] = File.ReadAllText(Path.Join(i18n, "de.json")),
            ["en"] = File.ReadAllText(Path.Join(i18n, "en.json")),
        });
        engine.SetValue("replies", replies);
        engine.Execute(Browser);
        engine.SetValue("lang", language);
        engine.Modules.Add("harness",
            $$"""
            import { setLanguage, t } from './js/i18n.js';
            import { providersView } from './js/views/providers.js';
            export const shown = setLanguage(lang).then(async () => { {{script}} });
            """);
        return engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();
    }

    private const string Usage = """200 {"retentionDays":30,"since":"2026-12-01T00:00:00Z","providers":[]}""";

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void A_new_provider_s_embeddings_endpoint_is_sent_as_the_admin_filled_it_in(string language)
    {
        var sent = Run(language, """
            const view = await providersView();
            await button(view, t('providers.add')).handlers.click();
            const form = findNode(view, (n) => n.tag === 'form');
            const fill = { name: 'fake', baseUrl: 'http://127.0.0.1:1234/v1', narrationModel: 'fake-7b', embeddingModel: 'nomic-embed-text-v1.5',
              embeddingDimension: '768', embeddingBaseUrl: 'http://127.0.0.1:8081/v1', embeddingApiKey: 'embedding-key', embeddingPrefix: 'nomic' };
            for (const [name, value] of Object.entries(fill)) byName(form, name).value = value;
            await form.handlers.submit({ preventDefault() {} });
            return JSON.stringify(sent);
            """, new() { ["/api/admin/providers"] = "200 []", ["/api/admin/usage"] = Usage });

        using var document = JsonDocument.Parse(sent);
        var request = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(("POST", "/api/admin/providers"), (request.GetProperty("method").GetString(), request.GetProperty("url").GetString()));
        var body = request.GetProperty("body");
        Assert.Equal(("nomic-embed-text-v1.5", 768, "nomic", "http://127.0.0.1:8081/v1", "embedding-key", false),
            (body.GetProperty("embeddingModel").GetString(), body.GetProperty("embeddingDimension").GetInt32(), body.GetProperty("embeddingPrefix").GetString(),
             body.GetProperty("embeddingBaseUrl").GetString(), body.GetProperty("embeddingApiKey").GetString(), body.GetProperty("clearEmbeddingApiKey").GetBoolean()));
    }

    [Fact]
    public void An_existing_endpoint_is_shown_in_the_form_and_saved_back_unchanged_with_no_key_typed()
    {
        const string Provider = """
            200 [{"id":7,"name":"fake","baseUrl":"http://127.0.0.1:1234/v1","hasApiKey":true,"narrationModel":"fake-7b","contextSize":8192,"maxParallel":1,
            "dmContextMinimum":3000,"dmMaxTokens":2048,"calibrations":[],"embeddingBaseUrl":"http://127.0.0.1:8081/v1","hasEmbeddingApiKey":true,
            "embeddingModel":"nomic-embed-text-v1.5","embeddingDimension":768,"embeddingPrefix":"nomic","embeddingError":"connection_failed",
            "embeddingErrorAt":"2026-12-21T10:00:00Z"}]
            """;
        var shown = Run("en", """
            const view = await providersView();
            const list = view.html();
            await button(view, t('common.edit')).handlers.click();
            const form = findNode(view, (n) => n.tag === 'form');
            const values = ['embeddingModel', 'embeddingDimension', 'embeddingBaseUrl', 'embeddingPrefix'].map((n) => byName(form, n).value);
            await form.handlers.submit({ preventDefault() {} });
            return JSON.stringify({ list, values, sent, after: view.html() });
            """, new()
        {
            ["/api/admin/providers"] = Provider.Replace("\n", "", StringComparison.Ordinal),
            ["/api/admin/usage"] = Usage,
            ["/api/admin/providers/7"] = """200 {"id":7,"name":"fake","embeddingKeyForgotten":true}""",
        });

        using var document = JsonDocument.Parse(shown);
        var root = document.RootElement;
        // The list marks the endpoint and its background failure.
        Assert.Contains("Embeddings failing: The provider cannot be reached. ([en-date])", root.GetProperty("list").GetString());
        Assert.Equal(["nomic-embed-text-v1.5", "768", "http://127.0.0.1:8081/v1", "nomic"], root.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
        var request = Assert.Single(root.GetProperty("sent").EnumerateArray());
        Assert.Equal(("PUT", "/api/admin/providers/7"), (request.GetProperty("method").GetString(), request.GetProperty("url").GetString()));
        var body = request.GetProperty("body");
        Assert.Equal(("nomic-embed-text-v1.5", 768, "nomic", "http://127.0.0.1:8081/v1", false),
            (body.GetProperty("embeddingModel").GetString(), body.GetProperty("embeddingDimension").GetInt32(), body.GetProperty("embeddingPrefix").GetString(),
             body.GetProperty("embeddingBaseUrl").GetString(), body.GetProperty("clearEmbeddingApiKey").GetBoolean()));
        // No key typed: none is sent, and the stored one is kept.
        Assert.Equal(JsonValueKind.Null, body.GetProperty("embeddingApiKey").ValueKind);
        // A save that forgot the key (the endpoint moved to another server) says so, and nothing about the provider's own key.
        Assert.Contains("fake: the embeddings API key was removed, because the embeddings now go to another server.", root.GetProperty("after").GetString());
        Assert.DoesNotContain("fake: the stored API key was removed", root.GetProperty("after").GetString());
    }

    [Theory]
    [InlineData("en", "Stored encrypted, and sent only to the server it was entered for: a base URL on another server removes the stored key unless you enter a new one.",
        "fake: the stored API key was removed, because the base URL is now on another server.", "fake: the embeddings API key was removed")]
    [InlineData("de", "Wird verschlüsselt gespeichert und nur an den Server geschickt, für den er eingegeben wurde: Eine Basis-URL auf einem anderen Server entfernt den gespeicherten Schlüssel, wenn du keinen neuen eingibst.",
        "fake: Der gespeicherte API-Schlüssel wurde entfernt, weil die Basis-URL jetzt auf einem anderen Server liegt.",
        "fake: Der API-Schlüssel für Embeddings wurde entfernt")]
    public void The_form_says_before_and_after_a_save_that_the_key_does_not_go_to_another_server(string language, string hint, string removed,
        string embeddingRemoved)
    {
        var shown = Run(language, """
            const view = await providersView();
            await button(view, t('common.edit')).handlers.click();
            const form = findNode(view, (n) => n.tag === 'form');
            const before = form.html();
            byName(form, 'baseUrl').value = 'https://api.example.com/v1';
            await form.handlers.submit({ preventDefault() {} });
            return JSON.stringify({ before, after: view.html() });
            """, new()
        {
            ["/api/admin/providers"] = """200 [{"id":7,"name":"fake","baseUrl":"http://127.0.0.1:1234/v1","hasApiKey":true,"narrationModel":"fake-7b","contextSize":8192,"maxParallel":1,"dmContextMinimum":3000,"dmMaxTokens":2048,"calibrations":[]}]""",
            ["/api/admin/usage"] = Usage,
            ["/api/admin/providers/7"] = """200 {"id":7,"name":"fake","apiKeyForgotten":true,"embeddingKeyForgotten":true}""",
        });

        using var document = JsonDocument.Parse(shown);
        Assert.Contains(hint, document.RootElement.GetProperty("before").GetString());
        var after = document.RootElement.GetProperty("after").GetString();
        // Both keys can go in one save: the embeddings endpoint without a URL of its own moves with the base URL.
        Assert.Contains(removed, after);
        Assert.Contains(embeddingRemoved, after);
    }
}
