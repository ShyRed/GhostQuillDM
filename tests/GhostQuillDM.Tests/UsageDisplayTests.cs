using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The browser's usage display (wwwroot/js/views/usage.js, #29): token numbers are formatted by the browser's <c>Intl</c> in the UI
/// language, and the labels come from the German or English dictionary. Runs the real ES modules in Jint with a stand-in
/// <c>Intl.NumberFormat</c> that shows which language it was asked for, and <c>fetch</c> serving the real dictionaries.
/// </summary>
public sealed class UsageDisplayTests
{
    private const string Browser =
        """
        globalThis.Intl = { NumberFormat: class { constructor(locale) { this.locale = locale; } format(n) { return `[${this.locale}:${n}]`; } } };
        globalThis.document.documentElement = {};
        globalThis.fetch = async (url) => ({ ok: true, json: async () => JSON.parse(dictionaries[url.includes('/de.') ? 'de' : 'en']) });
        """;

    private static (string Facts, string Total) Show(string language, string usage)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        var i18n = Path.Join(BrowserModules.WwwRoot(), "i18n");
        engine.SetValue("dictionaries", new Dictionary<string, string>
        {
            ["de"] = File.ReadAllText(Path.Join(i18n, "de.json")),
            ["en"] = File.ReadAllText(Path.Join(i18n, "en.json")),
        });
        engine.Execute(Browser);
        engine.SetValue("lang", language);
        engine.Execute($"globalThis.usage = {usage};");
        engine.Modules.Add("harness",
            """
            import { setLanguage } from './js/i18n.js';
            import { usageFacts, usageTotal } from './js/views/usage.js';
            export const shown = setLanguage(lang).then(() => [usageFacts(usage).html(), usageTotal(usage)]);
            """);
        var shown = engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsArray();
        return (shown[0].AsString(), shown[1].AsString());
    }

    private const string Reported =
        "{ calls: 3, promptTokens: 1234567, completionTokens: 4321, reasoningTokens: 0, estimatedCalls: 0, totalTokens: 1238888 }";

    [Fact]
    public void English_totals_use_the_browsers_english_number_format_and_english_labels()
    {
        var (facts, total) = Show("en", Reported);

        Assert.Equal("[en:1238888]", total);
        Assert.Contains("<dt>Prompt tokens</dt><dd class=\"num\">[en:1234567]</dd>", facts);
        Assert.Contains("<dt>Completion tokens</dt><dd class=\"num\">[en:4321]</dd>", facts);
        Assert.Contains("<dt>Total tokens</dt><dd class=\"num\">[en:1238888]</dd>", facts);
        Assert.Contains("<dt>LLM calls</dt><dd class=\"num\">[en:3]</dd>", facts);
        Assert.DoesNotContain("estimate", facts);
    }

    [Fact]
    public void German_totals_use_the_browsers_german_number_format_and_german_labels()
    {
        var (facts, total) = Show("de", Reported);

        Assert.Equal("[de:1238888]", total);
        Assert.Contains("<dt>Prompt-Tokens</dt><dd class=\"num\">[de:1234567]</dd>", facts);
        Assert.Contains("<dt>Antwort-Tokens</dt><dd class=\"num\">[de:4321]</dd>", facts);
        Assert.Contains("<dt>Tokens gesamt</dt><dd class=\"num\">[de:1238888]</dd>", facts);
        Assert.Contains("<dt>LLM-Aufrufe</dt><dd class=\"num\">[de:3]</dd>", facts);
    }

    [Theory]
    [InlineData("en", "≈ [en:240]", "[en:1] of [en:2] calls")]
    [InlineData("de", "≈ [de:240]", "[de:1] von [de:2] Aufrufen")]
    public void Totals_with_estimated_calls_are_marked_as_estimates(string language, string expectedTotal, string expectedNote)
    {
        var (facts, total) = Show(language,
            "{ calls: 2, promptTokens: 200, completionTokens: 40, reasoningTokens: 10, estimatedCalls: 1, totalTokens: 240 }");

        Assert.Equal(expectedTotal, total);
        Assert.Contains(expectedNote, facts);
    }
}
