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
