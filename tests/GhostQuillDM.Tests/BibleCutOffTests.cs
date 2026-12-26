using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// A campaign bible whose call ends by its token cap (#87, spec §3): it is asked for once more with a larger cap, and if that does not help, the
/// longer of the two texts is kept up to its last complete sentence or line. Nobody but the host ever sees the bible, so a cut one must not pass
/// unnoticed: the server log says so, without its text.
/// </summary>
public sealed class BibleCutOffTests : IAsyncDisposable
{
    private const string Whole = "**Setting**\n- The harbour.\n\n**Secrets**\n- The king lives.";
    private const string Half = "**Setting**\n- The harbour of Sorrel. It is ha";
    private const string HalfKept = "**Setting**\n- The harbour of Sorrel.";

    private readonly CapturedLogs _logs = new();
    private TestApp? _app;
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app?.Dispose();
    }

    /// <summary>How long a reply may be silent, for the app <see cref="Table(int, Func{HttpContext, Task}[])"/> starts.</summary>
    private string _idleTimeout = IdleTimeoutFor("stalls");

    private Task<Table> Table(int dmMaxTokens, params Func<HttpContext, Task>[] script) => Table(new Dictionary<string, string>
    {
        ["GhostQuill:DmMaxTokens"] = $"{dmMaxTokens}",
        ["GhostQuill:LlmIdleTimeout"] = _idleTimeout,
        ["GhostQuill:LlmCallTimeout"] = "00:00:04",
        ["GhostQuill:LlmRetryDelay"] = "00:00:00.100",
    }, "en", script);

    private Task<Table> Table(params Func<HttpContext, Task>[] script) => Table(2048, script);

    private async Task<Table> Table(Dictionary<string, string> settings, string language, params Func<HttpContext, Task>[] script)
    {
        _app = new TestApp(services: s => s.AddSingleton<ILoggerProvider>(_logs), settings: settings);
        return _table = await Infrastructure.Table.CreateAsync(_app, Sequence(script), language: language);
    }

    /// <summary>A reply that reaches its token cap after <paramref name="text"/>.</summary>
    private static Func<HttpContext, Task> CutOff(string text) => Stream(Delta(text), Finish("length"), "[DONE]");

    private static async Task SetContext(Table table, int contextSize) =>
        (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}",
            new { name = "fake", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b", contextSize, maxParallel = 2 })).EnsureSuccessStatusCode();

    private static async Task SetPremise(Table table, string premise) =>
        (await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}", new
        {
            title = "Long", premise, genre = "", tone = "", lines = "", veils = "", providerId = table.ProviderId, deathMode = "heroic",
            attributes = new[] { "Strength", "Agility", "Wits", "Charm" }, attributeMin = -2, attributeMax = 3, maxPlayers = 4, maxHp = 10,
        })).EnsureSuccessStatusCode();

    private static async Task<string> Bible(Table table) =>
        (await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible"))!.Text;

    private static List<int> Caps(Table table) => [.. table.Llm.Requests.Select(r => r.Body.GetProperty("max_tokens").GetInt32())];

    private static async Task Begins(Table table)
    {
        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();
        Assert.Equal(("active", null), (settled.State, settled.StartFailure));
    }

    private IEnumerable<string> BibleWarnings => _logs.Warnings.Where(m => m.Contains("campaign bible", StringComparison.Ordinal));

    [Fact]
    public async Task A_bible_cut_off_by_its_token_cap_is_written_once_more_with_a_larger_one()
    {
        var table = await Table(CutOff(Half), Reply(Whole), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(Whole, await Bible(table));
        Assert.Contains("The king lives.", table.Llm.Requests[2].Body.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal([2048, 4096, 2048], Caps(table));
        Assert.Equal(table.Llm.Requests[0].Body.GetProperty("messages").GetRawText(), table.Llm.Requests[1].Body.GetProperty("messages").GetRawText());
        var calls = await table.Admin.WaitForCallsAsync(table.Id, 3);
        Assert.Equal([("bible", false), ("bible", true), ("opening", false)], calls.Select(c => (c.Purpose, c.Retry)));
        var (first, second) = (await table.Admin.CallOk(calls[0].Id), await table.Admin.CallOk(calls[1].Id));
        Assert.Equal((2048, "length", Half), (first.MaxTokens, first.FinishReason, first.Response));
        Assert.Equal((4096, "stop", Whole), (second.MaxTokens, second.FinishReason, second.Response));
        Assert.Empty(BibleWarnings);
    }

    [Fact]
    public async Task A_bible_whose_whole_cap_went_into_thinking_is_written_with_the_larger_one()
    {
        var table = await Table(Failing("empty_cut_off"), Reply(Whole), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(Whole, await Bible(table));
        Assert.Equal([2048, 4096, 2048], Caps(table));
    }

    [Theory]
    [InlineData(32768, 2048, 2048, 8192)]
    [InlineData(8192, 200, 200, 800)]
    [InlineData(8192, 9000, 2048, 4096)]
    [InlineData(16384, 3000, 3000, 8192)]
    public async Task The_larger_cap_is_four_times_the_first_but_at_most_half_the_context(int context, int dmMaxTokens, int first, int second)
    {
        var table = await Table(dmMaxTokens, CutOff(Half), Reply(Whole), Reply("The tide turns."));
        await SetContext(table, context);

        await Begins(table);

        Assert.Equal([first, second, first], Caps(table));
    }

    [Fact]
    public async Task The_larger_cap_leaves_the_context_room_for_the_prompt()
    {
        var table = await Table(CutOff(Half), Reply(Whole), Reply("The tide turns."));
        await SetPremise(table, new string('x', 4000));
        await SetContext(table, 3072);

        await Begins(table);

        // The usual estimate: 3.2 characters a token in English before anything was measured, and 8 tokens a message.
        var prompt = table.Llm.Requests[0].Body.GetProperty("messages").EnumerateArray()
            .Sum(m => 8 + (int)Math.Ceiling(m.GetProperty("content").GetString()!.EnumerateRunes().Count() / 3.2));
        Assert.InRange(3072 - prompt, 769, 1535);
        Assert.Equal([768, 3072 - prompt, 768], Caps(table));
    }

    [Fact]
    public async Task Without_room_for_a_larger_cap_the_cut_bible_is_kept_up_to_its_last_sentence_without_a_second_call()
    {
        var table = await Table(CutOff(Half), Reply("The tide turns."));
        await SetPremise(table, new string('x', 4000));
        await SetContext(table, 2048);

        await Begins(table);

        Assert.Equal([512, 512], Caps(table));
        Assert.Equal(HalfKept, await Bible(table));
        Assert.Single(BibleWarnings);
    }

    [Fact]
    public async Task Without_room_for_a_larger_cap_a_bible_without_text_fails_the_start()
    {
        var table = await Table(Failing("empty_cut_off"));
        await SetPremise(table, new string('x', 4000));
        await SetContext(table, 2048);

        await table.StartOk();

        Assert.Equal(new StartFailureRow("bible", "empty_reply_cut_off"), (await table.WaitForOpeningAsync()).StartFailure);
        Assert.Single(table.Llm.Requests);
    }

    [Theory]
    [InlineData(Half, "**Setting**\n- A cave", HalfKept)]
    [InlineData("**Setting**\n- A cave", Half, HalfKept)]
    [InlineData("", Half, HalfKept)]
    // The second is longer, but none of it is complete.
    [InlineData("A cave. It", "The harbour of Sorrel, where the king hides from the ", "A cave.")]
    public async Task If_both_are_cut_off_the_longer_is_kept_up_to_its_last_sentence_and_the_log_says_so_without_its_text(string first, string second, string kept)
    {
        var table = await Table(CutOff(first), CutOff(second), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(kept, await Bible(table));
        Assert.Equal(3, table.Llm.Requests.Count);
        var warning = Assert.Single(BibleWarnings);
        Assert.Contains($"adventure {table.Id} ", warning);
        Assert.All(_logs.Messages, m => Assert.False(m.Contains("Sorrel", StringComparison.Ordinal) || m.Contains("cave", StringComparison.Ordinal), m));
    }

    [Theory]
    [MemberData(nameof(TransientFailures), MemberType = typeof(FakeLlmServer))]
    [MemberData(nameof(DeterministicFailures), MemberType = typeof(FakeLlmServer))]
    public async Task If_the_larger_call_fails_it_is_not_retried_and_the_first_text_is_kept(string how, string code)
    {
        _idleTimeout = IdleTimeoutFor(how);
        var table = await Table(CutOff(Half), Failing(how), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(HalfKept, await Bible(table));
        Assert.Equal([2048, 4096, 2048], Caps(table));
        Assert.Contains(code == "empty_reply_cut_off" ? "the larger one too" : code, Assert.Single(BibleWarnings));
        if (code == "timeout")
        {
            // Both waits end as timeout; the gateway's line says which one ran out.
            Assert.Contains($"failed: timeout ({(how == "stalls" ? "Idle" : "CallCap")}).",
                Assert.Single(_logs.Messages, m => m.StartsWith("The LLM call ", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task What_the_larger_call_wrote_before_it_failed_is_kept_if_it_is_the_longer_text()
    {
        // A slow model may well reach the call's time cap (or stall) with most of the bible written.
        var table = await Table(CutOff(Half), StreamThenStall(Delta(Whole), Delta("\n- The que")), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(Whole, await Bible(table));
        Assert.Single(BibleWarnings);
    }

    [Theory]
    [InlineData("empty_cut_off", "empty_reply_cut_off")]
    [InlineData("empty", "empty_reply")]
    [InlineData("http_500", "http_error")]
    [InlineData("dropped_mid_stream", "connection_lost")]
    public async Task Without_any_text_the_start_fails_with_what_happened_last(string how, string code)
    {
        var table = await Table(Failing("empty_cut_off"), Failing(how), Reply(Whole), Reply("The tide turns."));

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("bible", code)), (settled.State, settled.StartFailure));
        Assert.Equal(2, table.Llm.Requests.Count);
        Assert.DoesNotContain(BibleWarnings, m => m.Contains("kept", StringComparison.Ordinal));
        // Starting again writes a new bible, with the first cap again.
        await Begins(table);
        Assert.Equal([2048, 4096, 2048, 2048], Caps(table));
        Assert.Equal(Whole, await Bible(table));
    }

    [Fact]
    public async Task A_bible_with_nothing_but_half_a_sentence_counts_as_none()
    {
        var table = await Table(CutOff("The harbour of"), CutOff("The harb"));

        await table.StartOk();

        Assert.Equal(new StartFailureRow("bible", "empty_reply_cut_off"), (await table.WaitForOpeningAsync()).StartFailure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_automatic_retry_comes_first_and_a_start_makes_at_most_three_bible_calls(bool succeeds)
    {
        var table = await Table(Failing("http_503"), CutOff(Half), succeeds ? Reply(Whole) : Failing("http_503"), Reply("The tide turns."));

        await Begins(table);

        Assert.Equal(succeeds ? Whole : HalfKept, await Bible(table));
        Assert.Equal([2048, 2048, 4096, 2048], Caps(table));
        var calls = await table.Admin.WaitForCallsAsync(table.Id, 4);
        Assert.Equal([("bible", false), ("bible", true), ("bible", true), ("opening", false)], calls.Select(c => (c.Purpose, c.Retry)));
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("delete")]
    public async Task Finishing_or_deleting_the_adventure_cancels_the_larger_call(string how)
    {
        // The usual timeouts, so nothing but the cancellation can end the call before the stream's own gate of 10 s opens.
        var aborted = new TaskCompletionSource();
        var table = await Table([], "en", CutOff(Half), NoticeAbort(aborted, Stream(new TaskCompletionSource().Task, Delta(Whole), Finish(), "[DONE]")), Reply("Never."));
        await table.StartOk();
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 2, "the larger call");

        var response = how == "finish" ? await table.Lifecycle("finish") : await table.Alice.DeleteAsync($"/api/adventures/{table.Id}");
        Assert.True(response.IsSuccessStatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (how == "finish")
        {
            Assert.Equal("cancelled", (await table.Admin.WaitForCallsAsync(table.Id, 2))[1].Outcome);
            Assert.Equal(("failed", "adventure_finished", ""),
                (_app!.Text("SELECT status FROM campaign_bibles"), _app!.Text("SELECT error FROM campaign_bibles"), _app!.Text("SELECT text FROM campaign_bibles")));
        }
        else
        {
            Assert.Equal(0, _app!.Count("campaign_bibles"));
        }
        Assert.Equal(2, table.Llm.Requests.Count);
        Assert.Equal(0, _app!.Count("rounds"));
        Assert.Empty(BibleWarnings);
    }

    [Fact]
    public async Task A_larger_call_that_outlives_its_start_does_not_touch_the_next_starts_bible()
    {
        var gate = new TaskCompletionSource();
        var table = await Table(CutOff(Half), Stream(gate.Task, Delta("The old bible. It is cu"), Finish("length"), "[DONE]"), Reply(Whole), Reply("The tide turns."));
        await table.StartOk();
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 2, "the larger call");
        await _app!.Services.GetRequiredService<TurnStore>().FailStartAsync(table.Id, "server_error", null, null, DateTimeOffset.UtcNow);
        await table.StartOk();

        gate.SetResult();
        await table.WaitForOpeningAsync();

        Assert.Equal(Whole, await Bible(table));
        Assert.Equal(4, table.Llm.Requests.Count);
        Assert.Equal(1, _app!.Count("dm_turns"));
        // Nothing of the old start was kept, so there is nothing to warn of.
        Assert.Empty(BibleWarnings);
    }

    [Fact]
    public async Task A_bible_too_long_for_the_openings_context_is_cut_in_its_prompt_only_also_when_the_start_or_the_opening_is_repeated()
    {
        // German on 8k with four long sheets, and a wordy model whose larger call writes some 3,000 tokens.
        var bible = "**Schauplatz**\n" + string.Concat(Enumerable.Range(1, 200).Select(i => $"- Geheimnis {i}: Der König lebt unter dem Hafen.\n")).TrimEnd();
        var table = await Table([], "de", CutOff(Half), Reply(bible), Failing("http_400"), Reply("Die Flut kommt."), Reply("Die Flut geht."));
        await table.HostPlaysAsync(); // Corin, beside bob's Mira.
        foreach (var name in new[] { "carol", "dave" })
        {
            var (player, me) = await _app!.ActiveUser(table.Admin, name);
            await player.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), me);
            var sheet = CharacterApi.Mira($"Sir {name}");
            sheet["background"] = string.Concat(Enumerable.Repeat("Kartograf im Exil. ", 125));
            await player.CreateCharacterOk(table.Id, sheet);
        }

        await table.StartOk();
        Assert.Equal(new StartFailureRow("opening", "http_error"), (await table.WaitForOpeningAsync()).StartFailure);
        Assert.Equal(bible, await Bible(table));

        // Started again, the opening is written from the kept bible; then the host has it written once more.
        await Begins(table);
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/turn/regenerate", new { round = 0 })).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 5, "the regenerated opening's request");

        Assert.Equal([2048, 4096, 2048, 2048, 2048], Caps(table));
        foreach (var request in table.Llm.Requests.Skip(2))
        {
            var texts = request.Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
            Assert.Contains("- Geheimnis 1: ", texts[0]);
            Assert.Contains("[…gekürzt]", texts[0]);
            Assert.DoesNotContain("- Geheimnis 200: ", texts[0]);
            Assert.Contains("Sir dave", texts[0]);
            // Prompt and reply fill the context by the usual estimate (2.7 characters a token in German, 8 tokens a message), and no more.
            Assert.InRange(texts.Sum(t => 8 + (t.EnumerateRunes().Count() / 2.7)) + 2048, 8192 - 30, 8192);
        }
        Assert.Equal(bible, await Bible(table));
    }

    [Theory]
    [InlineData("- She lied.\n- **Olm", "- She lied.")]
    // Headings alone are no text: Markdown's, and lines that are only a bold label.
    [InlineData("**Setting**\n- The harb", "")]
    [InlineData("# The Drowned Crown\n\n---\n\n## Setting\n\nThe harb", "")]
    [InlineData("**Setting:**\n\n__Key NPCs__:\n1. **Runa**\n- **Olm**:\n   - Innk", "")]
    [InlineData("```\n**Setting**\n", "")]
    [InlineData("**Setting**\n- A harbour\n**Secrets**\n- The k", "**Setting**\n- A harbour\n**Secrets**")]
    [InlineData("**Setting**: a harbour\n- The k", "**Setting**: a harbour")]
    [InlineData("**The king lives.**\n- The k", "**The king lives.**")]
    [InlineData("**Runa** and **Olm**\n- The k", "**Runa** and **Olm**")]
    [InlineData("#1 suspect\n- The k", "#1 suspect")]
    public void A_text_of_nothing_but_headings_is_none(string text, string expected) => Assert.Equal(expected, CutOffText.Ended(text));

    [Fact]
    public void Ending_a_text_takes_no_longer_for_a_long_run_of_marks()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();

        // What a model stuck in a loop may write.
        Assert.Equal("She lied.", CutOffText.Ended("She lied. He" + new string('.', 60_000) + "a"));
        Assert.Equal("She lied.", CutOffText.Ended("She lied. He" + new string('!', 60_000) + " a"));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"{started.Elapsed}");
    }

    [Theory]
    // English and German sentences, also within quotes, brackets and emphasis.
    [InlineData("She lied. He kn", "She lied.")]
    [InlineData("She lied! Did he know? Per", "She lied! Did he know?")]
    [InlineData("Er schwieg… Dann gi", "Er schwieg…")]
    [InlineData("„Geh jetzt!“ Sie dreh", "„Geh jetzt!“")]
    [InlineData("Er ruht. „Geh jetzt!“, sagte si", "Er ruht.")]
    [InlineData("Er ruht. „Geh jetzt!“ sagte si", "Er ruht.")]
    [InlineData("»Komm.« Sie gi", "»Komm.«")]
    [InlineData("**He lied (twice.)** Then h", "**He lied (twice.)**")]
    [InlineData("She waits… and wai", "")]
    // Dots that end no sentence: numbers, initials, abbreviations, before a small letter and where the text breaks off.
    [InlineData("Er kam. Am 3. Mai st", "Er kam.")]
    [InlineData("Er kam. Es kostet 3.", "Er kam.")]
    [InlineData("Er kam. Waffen, z. B. Dolche u", "Er kam.")]
    [InlineData("Er kam. Dann ging er zu Dr.", "Er kam.")]
    [InlineData("Er kam. Prof. Weber wei", "Er kam.")]
    [InlineData("Er kam. Die Gilde bzw. der Ra", "Er kam.")]
    [InlineData("Er kam. Es sind ca. 20 Ma", "Er kam.")]
    [InlineData("She came. Mrs. Hollow kno", "She came.")]
    [InlineData("She came. It is led by Rev. Marsh, wh", "She came.")]
    [InlineData("She came. Guards of Col. Brandt and Gen. Hale", "She came.")]
    [InlineData("She came. The Hale Bros. Compa", "She came.")]
    [InlineData("Er kam. Bgm. Olm wei", "Er kam.")]
    [InlineData("Er kam. Die ehem. Wache", "Er kam.")]
    [InlineData("She came. Traps, e.g. *old* one", "She came.")]
    [InlineData("Er kam. König Ludwig XIV. Er wa", "Er kam.")]
    // A complete last sentence stays, with or without the line's end.
    [InlineData("She lied. He knew.", "She lied. He knew.")]
    [InlineData("- She lied.\n- He knew\n", "- She lied.\n- He knew")]
    // Markdown lists and headings: complete lines need no full stop.
    [InlineData("**Setting**\n- A harbour\n- A tower of gla", "**Setting**\n- A harbour")]
    [InlineData("**NPCs**\n- *Runa*: innkeeper. *Wants:* the townsfolk to stop asking ", "**NPCs**\n- *Runa*: innkeeper.")]
    [InlineData("1. The storm\r\n2. The wre", "1. The storm")]
    [InlineData("1. The storm\n2. ", "1. The storm")]
    [InlineData("- A harbour\n\n**Fac", "- A harbour")]
    // Emoji: kept whole or not at all.
    [InlineData("The dragon 🐉 sleeps. 🐉 It wa", "The dragon 🐉 sleeps.")]
    [InlineData("- 🐉\n- 🐉🐉", "- 🐉")]
    [InlineData("The dragon sleeps. \ud83d", "The dragon sleeps.")]
    // Nothing is complete.
    [InlineData("The harbour of Sor", "")]
    [InlineData("**Setting", "")]
    [InlineData(" \n ", "")]
    [InlineData("", "")]
    public void A_text_ends_at_its_last_complete_sentence_or_line(string text, string expected) =>
        Assert.Equal(expected, CutOffText.Ended(text));
}
