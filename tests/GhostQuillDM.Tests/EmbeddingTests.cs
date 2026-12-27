using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

public sealed record EmbeddingProviderRow(long Id, string Name, bool HasApiKey, string? EmbeddingBaseUrl, bool HasEmbeddingApiKey, string? EmbeddingModel,
    int? EmbeddingDimension, string EmbeddingPrefix);
public sealed record EmbeddingTestRow(string? RequestedModel, int? ConfiguredDimension, int? Dimension, string? AnsweringModel, bool ModelSubstituted,
    long? LatencyMs, string? Error, string? Message);

/// <summary>
/// The optional embeddings for retrieval (#24, spec §6 and §7, ADR-0011, ADR-0029), end to end against the scripted provider's <c>/v1/embeddings</c>:
/// the provider's embeddings endpoint and its test, a dimension mismatch and a substituted model stored nowhere, memories embedded after they are
/// archived and backfilled at a bounded rate in batches, vectors invalidated by a model or scheme change and kept in step by rebuilds and
/// deletions, the cosine's part in a DM turn's retrieval, the prompt byte for byte the full-text one without vectors, with a failing embedding
/// call or one past the query's timeout, and migration 0021 on a populated version 20 database.
/// </summary>
public sealed class EmbeddingTests(ITestOutputHelper output) : IAsyncDisposable
{
    /// <summary>What takes a database back from migration 0023 (the reading positions, #146). The undo of a later migration goes in front of it.</summary>
    public const string UndoMigration0023 = "DROP TABLE reading_positions;";

    /// <summary>What takes a database back from migration 0022 (what the secret guard withheld, #68).</summary>
    private const string UndoMigration0022 = UndoMigration0023 + " ALTER TABLE round_archives DROP COLUMN withheld;";

    /// <summary>What takes a database back from migration 0021, for tests that migrate an older one again.</summary>
    public const string UndoMigration0021 = UndoMigration0022 + " DROP TABLE memory_vector_failures; DROP TABLE memory_vectors; "
        + "ALTER TABLE providers DROP COLUMN embedding_version; ALTER TABLE providers DROP COLUMN embedding_base_url; "
        + "ALTER TABLE providers DROP COLUMN embedding_api_key_protected; ALTER TABLE providers DROP COLUMN embedding_model; "
        + "ALTER TABLE providers DROP COLUMN embedding_dimension; ALTER TABLE providers DROP COLUMN embedding_prefix;";

    private readonly List<IAsyncDisposable> _owned = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private TestApp? _app;

    private TestApp App => _app ??= NewApp();

    /// <summary>
    /// How long a test waits for background work (the embedder, the call log's writer, the DM's turn) before it gives up, and the query cap of the
    /// tests whose queries must work: generous, as a busy runner may be slow to schedule it. Only a failure takes this long.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>Waits until <paramref name="condition"/> holds, at most <see cref="Patience"/>: every wait of this class is on background work.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, string what) => PlayEvents.WaitUntilAsync(condition, what, Patience);

    private TestApp NewApp(string queryTimeout = "00:00:30", string batchInterval = "00:00:00", string retryDelay = "01:00:00",
        string callTimeout = "00:02:00") => new(dataDirectory: _directory, settings: new Dictionary<string, string>
    {
        ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050",
        ["GhostQuill:EmbeddingBatchInterval"] = batchInterval,
        ["GhostQuill:EmbeddingSweepInterval"] = "00:00:00.200",
        ["GhostQuill:EmbeddingRetryDelay"] = retryDelay,
        ["GhostQuill:EmbeddingQueryTimeout"] = queryTimeout,
        ["GhostQuill:EmbeddingCallTimeout"] = callTimeout,
    });

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in _owned)
        {
            await owned.DisposeAsync();
        }
        _app?.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    private async Task<FakeLlmServer> ServerAsync(Func<HttpContext, Task> script)
    {
        var server = await StartAsync(script);
        _owned.Add(server);
        return server;
    }

    private static object ProviderBody(string baseUrl, string? embeddingModel = "nomic-embed-text-v1.5", int? dimension = 768, string? prefix = "none",
        string? embeddingUrl = null, string? apiKey = null, string? embeddingKey = null, bool clearEmbeddingKey = false) => new
    {
        name = "fake",
        baseUrl,
        apiKey,
        narrationModel = "fake-7b",
        maxParallel = 2,
        embeddingBaseUrl = embeddingUrl,
        embeddingApiKey = embeddingKey,
        clearEmbeddingApiKey = clearEmbeddingKey,
        embeddingModel,
        embeddingDimension = dimension,
        embeddingPrefix = prefix,
    };

    private static async Task<EmbeddingTestRow> TestEmbeddingsOk(HttpClient admin, long providerId)
    {
        var response = await admin.PostAsync($"/api/admin/providers/{providerId}/test-embeddings", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<EmbeddingTestRow>())!;
    }

    private static async Task Save(Table table, object body) =>
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", body)).StatusCode);

    [Fact]
    public async Task Admins_configure_an_embeddings_endpoint_per_provider_and_its_test_reports_the_dimension_latency_and_model()
    {
        var chat = await ServerAsync(Reply("Hello."));
        var embeddings = await ServerAsync(Reply("never"));
        var (admin, _) = await App.Admin();

        var created = await admin.PostAsJsonAsync("/api/admin/providers", ProviderBody(chat.BaseUrl, prefix: "nomic", embeddingUrl: embeddings.BaseUrl,
            apiKey: "chat-key", embeddingKey: "embedding-key"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var provider = (await created.Content.ReadFromJsonAsync<EmbeddingProviderRow>())!;
        Assert.Equal((embeddings.BaseUrl, true, "nomic-embed-text-v1.5", 768, "nomic"),
            (provider.EmbeddingBaseUrl, provider.HasEmbeddingApiKey, provider.EmbeddingModel, provider.EmbeddingDimension, provider.EmbeddingPrefix));
        var listed = await admin.GetStringAsync("/api/admin/providers");
        Assert.DoesNotContain("embedding-key", listed);
        Assert.Contains("\"embeddingModel\":\"nomic-embed-text-v1.5\"", listed);

        // The test embeds a short text as a memory is embedded: with the scheme's document prefix, on the endpoint's own server, with its own key.
        var test = await TestEmbeddingsOk(admin, provider.Id);
        Assert.Equal(("nomic-embed-text-v1.5", (int?)768, (int?)768, "nomic-embed-text-v1.5", false), (test.RequestedModel, test.ConfiguredDimension,
            test.Dimension, test.AnsweringModel, test.ModelSubstituted));
        Assert.Null(test.Error);
        Assert.InRange(test.LatencyMs!.Value, 0, 10_000);
        var request = Assert.Single(embeddings.EmbeddingRequests);
        Assert.Equal("Bearer embedding-key", request.Authorization);
        Assert.Equal("nomic-embed-text-v1.5", request.Body.GetProperty("model").GetString());
        Assert.Equal(["search_document: The lighthouse keeper hid the silver key under the third step."], embeddings.EmbeddingInputs[0]);
        Assert.Empty(chat.EmbeddingRequests);
        // In the call log with its own purpose, its inputs as the prompt, and the server's usage of 0 (not an estimate).
        var calls = await admin.WaitForCallsAsync(null, 1);
        var call = Assert.Single(calls, c => c.Purpose == "embedding");
        Assert.Equal(("ok", (int?)0, false, "nomic-embed-text-v1.5"), (call.Outcome, call.PromptTokens, call.UsageEstimated, call.AnsweringModel));
        var detail = await admin.CallOk(call.Id);
        Assert.Equal([("input", "search_document: The lighthouse keeper hid the silver key under the third step.")],
            detail.Messages.Select(m => (m.Role, m.Content)));

        // The embeddings key goes only to the server it was entered for: when the endpoint moves to the provider's server without a new key, the
        // stored one is forgotten, and the provider's own key goes there instead.
        async Task<bool> SaveForgets(object body)
        {
            var saved = await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", body);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            return (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("embeddingKeyForgotten").GetBoolean();
        }
        // The save's answer says so, for the form to tell the admin.
        Assert.True(await SaveForgets(ProviderBody(chat.BaseUrl, prefix: "nomic")));
        Assert.False((await admin.GetFromJsonAsync<List<EmbeddingProviderRow>>("/api/admin/providers"))!.Single().HasEmbeddingApiKey);
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Equal("Bearer chat-key", chat.EmbeddingRequests[^1].Authorization);
        // Moved to another server with a new key, then to a third one without: the third gets none of them.
        var third = await ServerAsync(Reply("never"));
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", ProviderBody(chat.BaseUrl, prefix: "nomic",
            embeddingUrl: embeddings.BaseUrl, embeddingKey: "embedding-key-2"))).StatusCode);
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Equal("Bearer embedding-key-2", embeddings.EmbeddingRequests[^1].Authorization);
        Assert.True(await SaveForgets(ProviderBody(chat.BaseUrl, prefix: "nomic", embeddingUrl: third.BaseUrl)));
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Null(Assert.Single(third.EmbeddingRequests).Authorization);
        // A save that keeps the server keeps the key.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", ProviderBody(chat.BaseUrl, prefix: "nomic",
            embeddingUrl: embeddings.BaseUrl, embeddingKey: "embedding-key-3"))).StatusCode);
        Assert.False(await SaveForgets(ProviderBody(chat.BaseUrl, prefix: "nomic", embeddingUrl: embeddings.BaseUrl + "/")));
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Equal("Bearer embedding-key-3", embeddings.EmbeddingRequests[^1].Authorization);

        // Without a key of its own, an endpoint on another server gets no key at all: the chat key never leaves the provider's own server.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", ProviderBody(chat.BaseUrl, prefix: "nomic",
            embeddingUrl: embeddings.BaseUrl, clearEmbeddingKey: true))).StatusCode);
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Null(embeddings.EmbeddingRequests[^1].Authorization);
        // On the provider's own server (no URL of its own), it gets the provider's key.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", ProviderBody(chat.BaseUrl))).StatusCode);
        Assert.Null((await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Equal(("Bearer chat-key", "The lighthouse keeper hid the silver key under the third step."),
            (chat.EmbeddingRequests[^1].Authorization, chat.EmbeddingInputs[^1][0]));

        // Invalid settings are refused with their own code.
        foreach (var invalid in new[]
        {
            ProviderBody(chat.BaseUrl, dimension: null), ProviderBody(chat.BaseUrl, dimension: 0), ProviderBody(chat.BaseUrl, dimension: 9000),
            ProviderBody(chat.BaseUrl, prefix: "e5"), ProviderBody(chat.BaseUrl, embeddingUrl: "ftp://127.0.0.1/v1"),
        })
        {
            var refused = await admin.PostAsJsonAsync("/api/admin/providers", invalid);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("invalid_embeddings", await refused.ErrorCode());
        }
        // A provider without a model has no endpoint; the test says so.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", ProviderBody(chat.BaseUrl, embeddingModel: null,
            dimension: null))).StatusCode);
        Assert.Equal("embeddings_not_configured", (await TestEmbeddingsOk(admin, provider.Id)).Error);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/admin/providers/999/test-embeddings", null)).StatusCode);
        // Players cannot test.
        var (player, _) = await App.ActiveUser(admin, "bob");
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PostAsync($"/api/admin/providers/{provider.Id}/test-embeddings", null)).StatusCode);
    }

    /// <summary>A started adventure in round 1's player phase; the DM answers the bible, the opening, then <paramref name="turns"/>.</summary>
    private async Task<Table> PlayingAsync(Func<HttpContext, Task> archivist, params string[] turns)
    {
        var table = await Table.CreateAsync(App, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), .. turns.Select(t => Reply(t))]));
        table.Llm.Archivist = archivist;
        _owned.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static async Task PlayRoundAsync(Table table, int round, string action)
    {
        await table.ActOk(table.Bob, round, action);
        await table.WaitForPhaseAsync(round + 1, "players");
    }

    /// <summary>Answers round 0's Archivist request with <paramref name="facts"/>, later rounds with the quiet result.</summary>
    private static Func<HttpContext, Task> RoundZero(params (string Text, int Importance)[] facts) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        return Completion(user.Contains("Round 0.", StringComparison.Ordinal) ? Json(new
        {
            round_summary = "The party gathered.", summary_importance = 3,
            facts = facts.Select(f => new { text = f.Text, importance = f.Importance, visibility = "public", entities = Array.Empty<string>() }).ToArray(),
            thread_changes = Array.Empty<object>(), scene_ended = false,
        }) : QuietRound)(context);
    };

    private long Vectors(long adventureId, string where = "1 = 1") => App.Scalar($"SELECT COUNT(*) FROM memory_vectors WHERE adventure_id = $id AND {where}", adventureId);

    private long MemoryCount(long adventureId) => App.Scalar("SELECT COUNT(*) FROM memories WHERE adventure_id = $id", adventureId);

    /// <summary>Waits until every memory of the adventure has a vector of the provider's current model, dimension and scheme.</summary>
    private async Task WaitForVectorsAsync(long adventureId, string what) => await WaitUntilAsync(() => MemoryCount(adventureId) > 0
        && App.Scalar("""
            SELECT COUNT(*) FROM memories m JOIN adventures a ON a.id = m.adventure_id JOIN providers p ON p.id = a.provider_id
            WHERE m.adventure_id = $id AND NOT EXISTS (SELECT 1 FROM memory_vectors v WHERE v.memory_id = m.id AND v.provider_id = p.id
                AND v.model = p.embedding_model AND v.dimension = p.embedding_dimension AND v.prefix = p.embedding_prefix)
            """, adventureId) == 0, what);

    /// <summary>No vector without its memory, and every vector of the memory's adventure.</summary>
    private void AssertVectorsInStep() => Assert.Equal(0, App.Scalar(
        "SELECT COUNT(*) FROM memory_vectors v WHERE NOT EXISTS (SELECT 1 FROM memories m WHERE m.id = v.memory_id AND m.adventure_id = v.adventure_id)"));

    [Fact]
    public async Task A_dimension_mismatch_or_a_substituted_model_is_reported_by_its_code_and_stored_nowhere()
    {
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6)), "Gulls cry.", "Rain falls.", "Snow falls.");
        // The admin expects 512 dimensions; the server's model makes 768.
        await Save(table, ProviderBody(table.Llm.BaseUrl, dimension: 512));
        var test = await TestEmbeddingsOk(table.Admin, table.ProviderId);
        Assert.Equal(("embedding_dimension_mismatch", (int?)768, (int?)512), (test.Error, test.Dimension, test.ConfiguredDimension));

        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await WaitUntilAsync(() => table.Llm.EmbeddingRequests.Count >= 2, "the embedder's call");
        var calls = await table.Admin.WaitForCallsAsync(table.Id, 1);
        await WaitUntilAsync(() => App.Scalar("SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND purpose = 'embedding'", table.Id) >= 1,
            "the embedder's call in the call log");
        Assert.Equal("embedding_dimension_mismatch", (await table.Admin.CallsOk(table.Id)).Calls.First(c => c.Purpose == "embedding").Outcome);
        Assert.Equal(0, App.Count("memory_vectors"));
        Assert.NotEmpty(calls);

        // Another model answers (LM Studio answers an unknown id with the loaded one): its vectors are of no use either.
        table.Llm.Embeddings = Embed(model: "text-embedding-other");
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        test = await TestEmbeddingsOk(table.Admin, table.ProviderId);
        Assert.Equal(("embedding_model_substituted", true, "text-embedding-other", (int?)768), (test.Error, test.ModelSubstituted, test.AnsweringModel, test.Dimension));
        await WaitUntilAsync(() => App.Scalar("SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND outcome = 'embedding_model_substituted'",
            table.Id) >= 1, "the substituted call in the call log");
        Assert.Equal(0, App.Count("memory_vectors"));
        // Play went on all along.
        await PlayRoundAsync(table, 2, "Mira waits.");

        // With the right model the memories get their vectors.
        table.Llm.Embeddings = Embed();
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await WaitForVectorsAsync(table.Id, "the vectors of the right model");
        Assert.Equal(MemoryCount(table.Id), Vectors(table.Id, "model = 'nomic-embed-text-v1.5' AND dimension = 768 AND prefix = 'none' AND length(vector) = 3072"));
    }

    [Fact]
    public async Task Memories_get_vectors_after_they_are_archived_in_batches_and_a_model_or_scheme_change_rebuilds_and_deletions_keep_them_in_step()
    {
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6), ("HARBOUR-FACT: ships rot in the harbour.", 5)),
            "Gulls cry.", "Rain falls.", "Snow falls.", "Wind blows.");
        await Save(table, ProviderBody(table.Llm.BaseUrl));

        // Each round's memories get their vectors once it is archived: in the background, as calls of purpose "embedding" of the adventure.
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await WaitForVectorsAsync(table.Id, "round 0's vectors");
        Assert.Equal(3, MemoryCount(table.Id));
        await PlayRoundAsync(table, 2, "Mira waits.");
        await table.Admin.WaitForArchivedAsync(table.Id, 1);
        await WaitForVectorsAsync(table.Id, "round 1's vectors");
        Assert.Equal(4, Vectors(table.Id));
        Assert.Contains(table.Llm.EmbeddingInputs, inputs => inputs.Contains("MILL-FACT: the old mill burned down long ago."));
        // The call log is written in the background: wait for its row.
        await WaitUntilAsync(() => App.Scalar("SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND purpose = 'embedding' AND outcome = 'ok'",
            table.Id) >= 1, "the embedder's call in the call log");

        // Memories without a vector (here written behind the server's back, as before the endpoint was configured) are embedded 16 to a call. The
        // requests so far are counted before the memories are written: the embedder may send the first batch before the next statement runs.
        var before = table.Llm.EmbeddingRequests.Count;
        App.Scalar($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40)
            INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
            SELECT {table.Id}, (SELECT round_id FROM round_archives WHERE adventure_id = {table.Id} AND round = 0), 0, 'fact', 'Old fact number ' || i || '.', 3,
                'public', 'x' FROM n RETURNING 0
            """);
        await WaitForVectorsAsync(table.Id, "the backfill");
        var batches = table.Llm.EmbeddingInputs.Skip(before).Select(i => i.Count).ToList();
        Assert.Equal(40, batches.Sum());
        Assert.All(batches, count => Assert.InRange(count, 1, MemoryEmbedder.BatchSize));
        Assert.Equal(3, batches.Count);

        // A change of scheme invalidates the vectors at once, and they are made again with the document prefix.
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        Assert.Equal(0, Vectors(table.Id, "prefix = 'none'"));
        await WaitForVectorsAsync(table.Id, "the vectors of the new scheme");
        Assert.Equal(44, Vectors(table.Id, "prefix = 'nomic'"));
        Assert.Contains(table.Llm.EmbeddingInputs, inputs => inputs.Contains("search_document: MILL-FACT: the old mill burned down long ago."));
        // So does a change of model.
        await Save(table, ProviderBody(table.Llm.BaseUrl, embeddingModel: "text-embedding-multilingual-e5", prefix: "nomic"));
        Assert.Equal(0, Vectors(table.Id, "model = 'nomic-embed-text-v1.5'"));
        await WaitForVectorsAsync(table.Id, "the vectors of the new model");
        Assert.Equal(44, Vectors(table.Id, "model = 'text-embedding-multilingual-e5'"));

        // A rebuild drops its rounds' memories with their vectors; what it derives again gets new ones.
        var rebuiltIds = App.Text("SELECT group_concat(id) FROM (SELECT id FROM memories WHERE adventure_id = $id ORDER BY id)", table.Id);
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);
        AssertVectorsInStep();
        await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 2, "the rebuilt memory");
        await WaitForVectorsAsync(table.Id, "the rebuilt memories' vectors");
        AssertVectorsInStep();
        Assert.NotEqual(rebuiltIds, App.Text("SELECT group_concat(id) FROM (SELECT id FROM memories WHERE adventure_id = $id ORDER BY id)", table.Id));
        Assert.Equal(MemoryCount(table.Id), Vectors(table.Id));

        // Deleting the adventure deletes its memories with their vectors.
        Assert.NotEqual(0, App.Count("memory_vectors"));
        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Equal(0, App.Count("memory_vectors"));
    }

    [Fact]
    public async Task Backfill_runs_at_a_bounded_rate()
    {
        _app = NewApp(batchInterval: "00:00:00.300");
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6)), "Gulls cry.");
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        App.Scalar($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 46)
            INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
            SELECT {table.Id}, (SELECT round_id FROM round_archives WHERE adventure_id = {table.Id} AND round = 0), 0, 'fact', 'Old fact number ' || i || '.', 3,
                'public', 'x' FROM n RETURNING 0
            """);

        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await WaitForVectorsAsync(table.Id, "the backfill");

        // 48 memories, 16 to a call, a call every 300 ms at most.
        var requests = table.Llm.EmbeddingRequests;
        Assert.Equal([16, 16, 16], table.Llm.EmbeddingInputs.Select(i => i.Count));
        var gaps = requests.Zip(requests.Skip(1), (a, b) => (b.At - a.At).TotalMilliseconds).ToList();
        output.WriteLine($"Gaps between the backfill's calls: {string.Join(", ", gaps.Select(g => $"{g:F0} ms"))}");
        Assert.All(gaps, gap => Assert.True(gap >= 250, $"{gap} ms"));
    }

    /// <summary>The DM's latest turn request's messages, as JSON.</summary>
    private static string LatestPrompt(Table table) => table.DmRequests[^1].Body.GetProperty("messages").GetRawText();

    /// <summary>The memories block of the latest turn request's notes.</summary>
    private static string Remembered(Table table)
    {
        var notes = table.DmRequests[^1].Body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
        return notes[notes.IndexOf("Remembered:", StringComparison.Ordinal)..notes.LastIndexOf("</dm-notes>", StringComparison.Ordinal)];
    }

    /// <summary>The host regenerates round <paramref name="round"/>'s turn, and it is written (the <paramref name="count"/>th DM request).</summary>
    private async Task RegenerateAsync(Table table, int round, int count)
    {
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(round)).StatusCode);
        await WaitUntilAsync(() => table.DmRequests.Count >= count && table.Llm.Requests.Count >= count
            && App.Scalar($"SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = {round} AND d.status <> 'pending'",
                table.Id) >= count - 4, "the regenerated turn");
    }

    [Fact]
    public async Task Retrieval_adds_the_cosine_when_vectors_exist_and_is_byte_for_byte_the_full_text_one_without_them_or_when_the_query_fails()
    {
        // Every query of this test must reach the fake and come back: the cap is generous (30 s), so a slow runner cannot time one out. The cap
        // itself is the next test's.
        var table = await PlayingAsync(RoundZero(("WYRM-FACT: the wyrm sleeps beneath the glacier.", 2), ("MILL-FACT: the old mill burned down long ago.", 6),
                ("HARBOUR-FACT: ships rot in the harbour.", 5)),
            "Gulls cry.", "Rain falls.", "The ice cracks.", "The ice cracks again.", "The ice cracks once more.", "The ice cracks still.",
            "The ice cracks at last.");
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await PlayRoundAsync(table, 2, "Mira waits for the rain to stop.");
        // Round 3 is about the dragon: no memory has that word, but the wyrm fact means it (to the vectors).
        await PlayRoundAsync(table, 3, "Mira looks for the dragon.");
        var fullText = LatestPrompt(table);
        var block = Remembered(table);
        Assert.True(block.IndexOf("MILL-FACT", StringComparison.Ordinal) < block.IndexOf("HARBOUR-FACT", StringComparison.Ordinal)
            && block.IndexOf("HARBOUR-FACT", StringComparison.Ordinal) < block.IndexOf("WYRM-FACT", StringComparison.Ordinal), block);
        var requests = 5;

        // An endpoint, but no vectors yet (its calls fail): no query is embedded, and the prompt is the full-text one, byte for byte.
        table.Llm.Embeddings = Failing("http_500");
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        await WaitUntilAsync(() => table.Llm.EmbeddingRequests.Count >= 1, "the embedder's failed call");
        await RegenerateAsync(table, 3, ++requests);
        Assert.Equal(fullText, LatestPrompt(table));
        Assert.DoesNotContain(table.Llm.EmbeddingInputs, i => i[0].StartsWith("search_query: ", StringComparison.Ordinal));
        Assert.Equal(0, App.Count("memory_vectors"));

        // Vectors, but the query's call fails: the turn is written, and its prompt is the full-text one.
        bool IsQuery(JsonElement body) => body.GetProperty("input")[0].GetString()!.StartsWith("search_query: ", StringComparison.Ordinal);
        table.Llm.Embeddings = Route(IsQuery, Failing("http_500"), Embed());
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        await WaitForVectorsAsync(table.Id, "the vectors");
        await RegenerateAsync(table, 3, ++requests);
        Assert.Equal(fullText, LatestPrompt(table));
        Assert.Equal("The ice cracks once more.", table.TurnText(3));
        await WaitUntilAsync(() => App.Scalar("SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND purpose = 'embedding' AND round = 3 AND outcome = 'http_error'",
            table.Id) == 1, "the failed query in the call log");
        Assert.StartsWith("search_query: Mira looks for the dragon. Rain falls.", table.Llm.EmbeddingInputs[^1][0], StringComparison.Ordinal);

        // The query's vector has another dimension, or comes from another model: compared with nothing, and the prompt is the full-text one.
        table.Llm.Embeddings = Route(IsQuery, Embed(dimension: 512), Embed());
        await RegenerateAsync(table, 3, ++requests);
        Assert.Equal(fullText, LatestPrompt(table));
        table.Llm.Embeddings = Route(IsQuery, Embed(model: "text-embedding-other"), Embed());
        await RegenerateAsync(table, 3, ++requests);
        Assert.Equal(fullText, LatestPrompt(table));
        // Each phase's query is in the call log with its own outcome (the row is written in the background).
        await WaitUntilAsync(() => Outcomes(table.Id, 3, "embedding_dimension_mismatch") == 1, "the embedding_dimension_mismatch query in the call log");
        await WaitUntilAsync(() => Outcomes(table.Id, 3, "embedding_model_substituted") == 1, "the embedding_model_substituted query in the call log");

        // The query embedded in time: the wyrm fact, the most like the round, comes first, ahead of more important ones.
        table.Llm.Embeddings = Embed();
        await RegenerateAsync(table, 3, requests + 1);
        var semantic = Remembered(table);
        Assert.NotEqual(fullText, LatestPrompt(table));
        Assert.True(semantic.IndexOf("WYRM-FACT", StringComparison.Ordinal) < semantic.IndexOf("MILL-FACT", StringComparison.Ordinal), semantic);
        // The same memories, only in another order; and no vector of another scheme or model is ever compared (there are none of the current one
        // for another adventure, and those of the old scheme were deleted).
        Assert.Equal(block.Split('\n').Order(StringComparer.Ordinal), semantic.Split('\n').Order(StringComparer.Ordinal));
        var retrieval = App.Services.GetRequiredService<IMemoryRetrieval>();
        var query = new MemoryQuery(table.Id, 3, "en", [], ["Mira looks for the dragon."]);
        var watch = Stopwatch.StartNew();
        var timed = await retrieval.RetrieveAsync(query);
        var semanticMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var plain = await new FtsMemoryRetrieval(new GhostQuillDM.Data.Db(App.DatabasePath),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FtsMemoryRetrieval>.Instance).RetrieveAsync(query);
        var plainMs = watch.Elapsed.TotalMilliseconds;
        output.WriteLine($"Retrieval: {plainMs:F1} ms full-text only, {semanticMs:F1} ms with the query embedded.");
        Assert.Equal(plain.Select(m => m.Id).Order(), timed.Select(m => m.Id).Order());
        Assert.Equal("WYRM-FACT: the wyrm sleeps beneath the glacier.", timed[0].Text);
    }

    /// <summary>The adventure's embedding calls of round <paramref name="round"/> in the call log with <paramref name="outcome"/>.</summary>
    private long Outcomes(long adventureId, int round, string outcome)
    {
        using var connection = new SqliteConnection($"Data Source={App.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND purpose = 'embedding' AND round = $round AND outcome = $outcome";
        command.Parameters.AddWithValue("$id", adventureId);
        command.Parameters.AddWithValue("$round", round);
        command.Parameters.AddWithValue("$outcome", outcome);
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task A_query_past_its_cap_is_given_up_at_the_cap_logged_as_timeout_and_the_prompt_is_the_full_text_one_byte_for_byte()
    {
        // A short cap; the fake holds the query's answer back until the client gives the request up (at the cap), or the test ends.
        _app = NewApp(queryTimeout: "00:00:01");
        var cap = TimeSpan.FromSeconds(1);
        var heldBack = new TaskCompletionSource();
        try
        {
            var table = await PlayingAsync(RoundZero(("WYRM-FACT: the wyrm sleeps beneath the glacier.", 2), ("MILL-FACT: the old mill burned down long ago.", 6)),
                "Gulls cry.", "Rain falls.", "The ice cracks.", "The ice cracks again.");
            await PlayRoundAsync(table, 1, "Mira walks along the shore.");
            await PlayRoundAsync(table, 2, "Mira waits for the rain to stop.");
            await PlayRoundAsync(table, 3, "Mira looks for the dragon.");
            var fullText = LatestPrompt(table);
            bool IsQuery(JsonElement body) => body.GetProperty("input")[0].GetString()!.StartsWith("search_query: ", StringComparison.Ordinal);
            table.Llm.Embeddings = Route(IsQuery, Embed(holdUntil: heldBack.Task), Embed());
            await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
            await WaitForVectorsAsync(table.Id, "the vectors");

            // The DM turn goes on without the late query: its prompt is the full-text one, byte for byte, and the call log says why.
            await RegenerateAsync(table, 3, 6);
            Assert.Equal(fullText, LatestPrompt(table));
            await WaitUntilAsync(() => Outcomes(table.Id, 3, "timeout") == 1, "the late query in the call log");

            // The retrieval waits for the query no more than the cap: not before it, and well before the fake's own 60 s hold (the bound allows a slow
            // runner the search and a few seconds more).
            var query = new MemoryQuery(table.Id, 3, "en", [], ["Mira looks for the dragon."]);
            var watch = Stopwatch.StartNew();
            var late = await App.Services.GetRequiredService<IMemoryRetrieval>().RetrieveAsync(query);
            var lateMs = watch.Elapsed.TotalMilliseconds;
            output.WriteLine($"Retrieval with the query past its cap of {cap.TotalMilliseconds:F0} ms: {lateMs:F1} ms.");
            Assert.InRange(lateMs, cap.TotalMilliseconds - 100, (cap + TimeSpan.FromSeconds(5)).TotalMilliseconds);
            var plain = await new FtsMemoryRetrieval(new GhostQuillDM.Data.Db(App.DatabasePath),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FtsMemoryRetrieval>.Instance).RetrieveAsync(query);
            Assert.Equal(plain, late);
        }
        finally
        {
            heldBack.TrySetResult();
        }
    }

    /// <summary>
    /// The cap runs on a clock the test moves, once the query waits in the full lane or the server has it, so neither case can turn into the other.
    /// </summary>
    [Theory]
    [InlineData(true, "QueueWait")]
    [InlineData(false, "CallCap")]
    public async Task A_query_past_its_cap_is_logged_once_with_what_it_waited_for_the_queue_or_the_answer(bool laneFull, string kind)
    {
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6)), "Gulls cry.");
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        await WaitForVectorsAsync(table.Id, "the vectors");
        var release = new TaskCompletionSource();
        var arrived = new TaskCompletionSource();
        bool IsQuery(JsonElement body) => body.GetProperty("input")[0].GetString()!.StartsWith("search_query: ", StringComparison.Ordinal);
        table.Llm.Embeddings = Route(IsQuery, context =>
        {
            arrived.TrySetResult();
            return Embed(holdUntil: release.Task)(context);
        }, Embed());

        var services = App.Services;
        var queue = services.GetRequiredService<LlmJobQueue>();
        var options = services.GetRequiredService<IOptions<GhostQuillOptions>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var logs = new CapturedLogs();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var gateway = new LlmGateway(services.GetRequiredService<LlmClient>(), queue, services.GetRequiredService<CallLog>(), clock, options,
            loggers.CreateLogger<LlmGateway>());
        var relevance = new EmbeddingRelevance(services.GetRequiredService<MemoryVectorStore>(), services.GetRequiredService<ProviderStore>(),
            services.GetRequiredService<TokenCalibrationStore>(), gateway, options, loggers.CreateLogger<EmbeddingRelevance>());
        IMemoryRetrieval retrieval = new FtsMemoryRetrieval(new GhostQuillDM.Data.Db(App.DatabasePath), loggers.CreateLogger<FtsMemoryRetrieval>(), relevance);
        var running = 0;
        // Both of the lane's slots (maxParallel), held until the end of the test.
        var blockers = Enumerable.Range(0, laneFull ? 2 : 0).Select(_ => queue.RunAsync(
            new LlmJob(table.ProviderId, LlmJobPriority.Background, Embeddings: true), async _ =>
            {
                Interlocked.Increment(ref running);
                await release.Task;
                return true;
            })).ToList();
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref running) == blockers.Count, "the lane to fill");
            var search = retrieval.RetrieveAsync(new MemoryQuery(table.Id, 2, "en", [], ["Mira looks for the mill."]));
            if (laneFull)
            {
                await WaitUntilAsync(() => queue.QueuedCount(table.ProviderId, embeddings: true) == 1, "the query in the queue");
            }
            else
            {
                await arrived.Task.WaitAsync(Patience);
            }
            clock.Advance(options.Value.EmbeddingQueryTimeout);

            // The turn goes on with the full-text search.
            Assert.NotEmpty(await search.WaitAsync(Patience));
            Assert.Equal(
            [
                $"The LLM call embedding failed: timeout ({kind}). Adventure {table.Id}, round 2, provider {table.ProviderId}.",
                $"The query of round 2 of adventure {table.Id} could not be embedded (timeout); its retrieval goes on without embeddings.",
            ], logs.Messages);
            Assert.Equal(!laneFull, arrived.Task.IsCompleted);
            await WaitUntilAsync(() => Outcomes(table.Id, 2, "timeout") == 1, "the query in the call log");
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(blockers);
        }
    }

    [Fact]
    public async Task Without_an_endpoint_the_retrieval_equals_the_full_text_one()
    {
        var table = await PlayingAsync(RoundZero(("WYRM-FACT: the wyrm sleeps beneath the glacier.", 2), ("MILL-FACT: the old mill burned down long ago.", 6)),
            "Gulls cry.", "Rain falls.");
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await PlayRoundAsync(table, 2, "Mira looks for the dragon.");
        // Vectors of another provider's settings do not count either: written as an old scheme would have left them.
        App.Scalar("""
            INSERT INTO memory_vectors (memory_id, adventure_id, provider_id, model, dimension, prefix, vector)
            SELECT id, adventure_id, $id, 'old-model', 2, 'none', X'0000803F00000000' FROM memories RETURNING 0
            """, table.ProviderId);

        var query = new MemoryQuery(table.Id, 3, "en", [], ["Mira looks for the dragon.", "Rain falls."]);
        var registered = await App.Services.GetRequiredService<IMemoryRetrieval>().RetrieveAsync(query);
        var plain = await new FtsMemoryRetrieval(new GhostQuillDM.Data.Db(App.DatabasePath),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FtsMemoryRetrieval>.Instance).RetrieveAsync(query);
        Assert.NotEmpty(plain);
        Assert.Equal(plain, registered);
        // With an endpoint configured but no vectors of its model, the same, and no call at all.
        table.Llm.Embeddings = Failing("http_500");
        await Save(table, ProviderBody(table.Llm.BaseUrl, embeddingModel: "new-model"));
        Assert.Equal(plain, await App.Services.GetRequiredService<IMemoryRetrieval>().RetrieveAsync(query));
        Assert.DoesNotContain(table.Llm.EmbeddingInputs, i => i.Any(text => text.Contains("Mira looks for the dragon.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Migration_0021_on_a_populated_version_20_database_leaves_providers_without_embeddings_and_a_backfill_embeds_the_old_memories()
    {
        long id;
        long providerId;
        string baseUrl;
        await using (var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6), ("HARBOUR-FACT: ships rot in the harbour.", 5)),
            "Gulls cry.", "Rain falls."))
        {
            _owned.Remove(table);
            (id, providerId) = (table.Id, table.ProviderId);
            await PlayRoundAsync(table, 1, "Mira walks along the shore.");
            await PlayRoundAsync(table, 2, "Mira waits.");
            await table.Admin.WaitForArchivedAsync(table.Id, 1);
        }
        var memories = MemoryCount(id);
        _app!.Dispose();
        _app = null;
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = UndoMigration0021 + " PRAGMA user_version = 20;";
            command.ExecuteNonQuery();
        }

        var llm = await ServerAsync(Reply("never"));
        baseUrl = llm.BaseUrl;
        (await App.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        Assert.Equal(GhostQuillDM.Data.Migrator.Scripts().Max(s => s.Number), App.Scalar("PRAGMA user_version"));
        Assert.Equal(memories, MemoryCount(id));
        Assert.Equal("none|", App.Text("SELECT embedding_prefix || '|' || COALESCE(embedding_model, '') FROM providers WHERE id = $id", providerId));
        Assert.Equal(0, App.Count("memory_vectors"));
        var admin = App.Browser();
        Assert.Equal(HttpStatusCode.OK, (await admin.Login("admin")).StatusCode);
        var provider = (await admin.GetFromJsonAsync<List<EmbeddingProviderRow>>("/api/admin/providers"))!.Single();
        Assert.Null(provider.EmbeddingModel);
        Assert.Null(provider.EmbeddingDimension);
        Assert.Equal(("none", false), (provider.EmbeddingPrefix, provider.HasEmbeddingApiKey));

        // Once the provider has an endpoint, the memories archived before are backfilled.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{providerId}", ProviderBody(baseUrl))).StatusCode);
        await WaitForVectorsAsync(id, "the backfill of the old memories");
        Assert.Equal(memories, Vectors(id));
        Assert.All(llm.EmbeddingInputs, inputs => Assert.InRange(inputs.Count, 1, MemoryEmbedder.BatchSize));
    }

    private long Failures(long adventureId) => App.Scalar(
        "SELECT COUNT(*) FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id WHERE m.adventure_id = $id", adventureId);

    /// <summary>The provider as the admins' list shows it, with the newest failure of its background embedding.</summary>
    private static async Task<JsonElement> ProviderView(Table table) =>
        (await table.Admin.GetFromJsonAsync<JsonElement>("/api/admin/providers")).EnumerateArray().Single(p => p.GetProperty("id").GetInt64() == table.ProviderId);

    [Fact]
    public async Task One_memory_the_server_always_refuses_is_skipped_and_every_other_memory_still_gets_its_vector()
    {
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6), ("POISON-FACT: a text this server refuses.", 5),
            ("HARBOUR-FACT: ships rot in the harbour.", 5)), "Gulls cry.", "Rain falls.", "Snow falls.");
        // llama.cpp answers a batch holding one input too large for it with HTTP 500, every time.
        bool Poisoned(JsonElement body) => body.GetProperty("input").EnumerateArray().Any(i => i.GetString()!.Contains("POISON", StringComparison.Ordinal));
        table.Llm.Embeddings = Route(Poisoned, HttpError(500, """{"error":{"message":"input is too large to process. increase the physical batch size"}}"""),
            Embed());
        await Save(table, ProviderBody(table.Llm.BaseUrl));

        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        // The batch is split until the one input that fails alone is found; it is recorded, the others get their vectors.
        await WaitUntilAsync(() => Vectors(table.Id) == MemoryCount(table.Id) - 1 && Failures(table.Id) == 1, "all vectors but one");
        Assert.Equal("POISON-FACT: a text this server refuses.", App.Text(
            "SELECT m.text FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id WHERE m.adventure_id = $id", table.Id));
        Assert.Equal("http_error 1", App.Text("SELECT f.error || ' ' || f.attempts FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id "
            + "WHERE m.adventure_id = $id", table.Id));
        int PoisonCalls() => table.Llm.EmbeddingInputs.Count(i => i.Any(text => text.Contains("POISON", StringComparison.Ordinal)));
        var tried = PoisonCalls();

        // Its provider is not backed off: the next round's memories get theirs at once (the retry delay is an hour), and the refused memory is not
        // asked for again until it is due.
        await PlayRoundAsync(table, 2, "Mira waits for the rain to stop.");
        await table.Admin.WaitForArchivedAsync(table.Id, 1);
        await WaitUntilAsync(() => Vectors(table.Id) == MemoryCount(table.Id) - 1, "the next round's vectors");
        // That batch ran after the failure was recorded, and did not take the refused memory: it is due only in an hour.
        Assert.Equal(tried, PoisonCalls());
        var due = DateTimeOffset.Parse(App.Text("SELECT f.next_try_at FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id WHERE m.adventure_id = $id",
            table.Id)!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(due > DateTimeOffset.UtcNow + TimeSpan.FromMinutes(50), $"due {due:O}");
        Assert.False((await ProviderView(table)).TryGetProperty("embeddingError", out _));

        // Saving the provider gives it a fresh chance.
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await WaitUntilAsync(() => PoisonCalls() > tried, "the refused memory tried again");
        await WaitUntilAsync(() => App.Text("SELECT f.attempts || ' ' || f.version FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id "
            + "WHERE m.adventure_id = $id", table.Id) == "1 2", "the failure recorded for the new version");
        Assert.Equal(MemoryCount(table.Id) - 1, Vectors(table.Id));
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_backed_off_shown_on_the_providers_page_and_tried_again_when_the_back_off_ends()
    {
        _app = NewApp(retryDelay: "00:00:01");
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6)), "Gulls cry.", "Rain falls.");
        table.Llm.Embeddings = Refuse();
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        // A connection failure is about the whole endpoint: no memory is marked, the provider rests, and the providers page says why.
        string? shown = null;
        await WaitUntilAsync(() =>
        {
            shown = ProviderView(table).GetAwaiter().GetResult().TryGetProperty("embeddingError", out var error) ? error.GetString() : null;
            return shown is not null;
        }, "the failure on the providers page");
        Assert.Equal("connection_failed", shown);
        Assert.Equal(0, Failures(table.Id));

        // Once the back-off has passed, without a save, the provider is tried again; it works now, and the failure is gone from the page.
        table.Llm.Embeddings = Embed();
        await WaitForVectorsAsync(table.Id, "the vectors after the back-off");
        Assert.False((await ProviderView(table)).TryGetProperty("embeddingError", out _));
        // The call log says when each call began. Refused calls, one or more: a test slower than the back-off sees the next one refused too.
        // Then the call that worked. Each call began a back-off after the one before it.
        await WaitUntilAsync(() => App.Scalar("SELECT COUNT(*) FROM call_log WHERE adventure_id = $id AND purpose = 'embedding' AND outcome = 'ok'",
            table.Id) >= 1, "the successful call in the call log");
        var calls = (await table.Admin.CallsOk(table.Id)).Calls.Where(c => c.Purpose == "embedding").OrderBy(c => c.At).ToList();
        Assert.True(calls.Count >= 2, string.Join(", ", calls.Select(c => c.Outcome)));
        Assert.Equal([.. Enumerable.Repeat("connection_failed", calls.Count - 1), "ok"], calls.Select(c => c.Outcome));
        Assert.All(calls.Zip(calls.Skip(1), (a, b) => b.At - a.At), gap => Assert.True(gap >= TimeSpan.FromMilliseconds(900), $"{gap.TotalMilliseconds} ms"));
    }

    /// <summary>Writes an active adventure of the host (user 2) with provider <paramref name="providerId"/>, round 0 archived and its memories.</summary>
    private long AdventureWithMemories(long providerId, params string[] facts)
    {
        var id = App.Scalar($"""
            INSERT INTO adventures (host_id, title, language, max_players, invite_code, created_at, state, provider_id)
            VALUES (2, 'Second', 'en', 4, '{Guid.NewGuid():N}', '2026-12-01T00:00:00Z', 'active', {providerId}) RETURNING id
            """);
        App.Scalar($"""
            INSERT INTO rounds (adventure_id, number, created_at) VALUES ({id}, 0, '2026-12-01T00:00:00Z') RETURNING 0
            """);
        App.Scalar($"""
            INSERT INTO dm_turns (round_id, attempt, status, text, created_at)
            SELECT id, 1, 'done', 'Turn 0.', '2026-12-01T00:00:00Z' FROM rounds WHERE adventure_id = {id} RETURNING 0
            """);
        App.Scalar($"""
            UPDATE rounds SET final_dm_turn_id = (SELECT id FROM dm_turns WHERE round_id = rounds.id), final_at = '2026-12-01T00:00:00Z'
            WHERE adventure_id = {id} RETURNING 0
            """);
        App.Scalar($"""
            INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, archived_at)
            SELECT id, adventure_id, number, final_dm_turn_id, 0, '2026-12-01T00:00:00Z' FROM rounds WHERE adventure_id = {id} RETURNING 0
            """);
        foreach (var fact in facts)
        {
            App.Scalar($"""
                INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
                SELECT {id}, round_id, 0, 'fact', '{fact}', 5, 'public', 'x' FROM round_archives WHERE adventure_id = {id} RETURNING 0
                """);
        }
        return id;
    }

    [Fact]
    public async Task A_hanging_endpoint_holds_up_no_other_provider_and_a_call_made_before_a_save_neither_stores_old_vectors_nor_backs_the_provider_off()
    {
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6)), "Gulls cry.", "Rain falls.");
        var release = new TaskCompletionSource();
        table.Llm.Embeddings = Embed(holdUntil: release.Task);
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await WaitUntilAsync(() => table.Llm.EmbeddingRequests.Count >= 1, "the hanging call");

        // Another provider's adventure gets its vectors while the first endpoint hangs.
        var other = await ServerAsync(Reply("never"));
        var created = await table.Admin.PostAsJsonAsync("/api/admin/providers", ProviderBody(other.BaseUrl));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var second = AdventureWithMemories((await created.Content.ReadFromJsonAsync<EmbeddingProviderRow>())!.Id, "A lantern swings.", "A gate creaks.");
        await WaitForVectorsAsync(second, "the other provider's vectors");
        Assert.Equal(0, Vectors(table.Id));

        // The admin changes the first endpoint's scheme while its call hangs: when the call comes back, its vectors are of an old key and are not
        // stored. The embedder starts the provider's next batch only once that one is done (one batch of a provider at a time), so when the next
        // batch's call arrives, held by the fake, the old batch has made its decision, and nothing of the new one is stored yet.
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        var next = new TaskCompletionSource();
        table.Llm.Embeddings = Embed(holdUntil: next.Task);
        release.SetResult();
        await WaitUntilAsync(() => table.Llm.EmbeddingInputs.Any(i => i[0].StartsWith("search_document: ", StringComparison.Ordinal)), "the next batch's call");
        Assert.Equal(0, Vectors(table.Id));
        next.SetResult();
        await WaitForVectorsAsync(table.Id, "the vectors of the new scheme");
        Assert.Equal(MemoryCount(table.Id), Vectors(table.Id, "prefix = 'nomic'"));

        // A call that fails about the whole endpoint after the provider was saved meanwhile backs nothing off: the new settings get their chance at
        // once (the retry delay is an hour).
        var aborted = new TaskCompletionSource();
        var calls = table.Llm.EmbeddingRequests.Count;
        table.Llm.Embeddings = async context =>
        {
            await Task.WhenAny(aborted.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            context.Abort();
        };
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await WaitUntilAsync(() => table.Llm.EmbeddingRequests.Count > calls, "the call that will fail");
        table.Llm.Embeddings = Embed();
        await Save(table, ProviderBody(table.Llm.BaseUrl, prefix: "nomic"));
        aborted.SetResult();
        await WaitForVectorsAsync(table.Id, "the vectors of the settings saved meanwhile");
        Assert.Equal(MemoryCount(table.Id), Vectors(table.Id, "prefix = 'nomic'"));
        Assert.Equal(0, Vectors(table.Id, "prefix = 'none'"));
    }

    [Theory]
    [InlineData("http_503")]
    [InlineData("http_500")]
    public async Task An_outage_answering_5xx_backs_the_provider_off_marks_no_memory_and_after_it_every_memory_gets_its_vector_at_once(string how)
    {
        _app = NewApp(retryDelay: "00:00:01");
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6), ("HARBOUR-FACT: ships rot in the harbour.", 5),
            ("TOWER-FACT: the tower leans.", 4)), "Gulls cry.", "Rain falls.");
        // The server is down behind its proxy (503), or answers every input with an error of its own (500): no input of a batch gets through.
        table.Llm.Embeddings = Failing(how);
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await WaitUntilAsync(() => (ProviderView(table).GetAwaiter().GetResult().TryGetProperty("embeddingError", out var error)
            ? error.GetString() : null) == "http_error", "the outage on the providers page");
        // About the whole endpoint, not its memories: none is marked as failing, so none waits after the outage.
        Assert.Equal(0, Failures(table.Id));

        // The server is back: once the provider's back-off has passed, every memory gets its vector in one go, and no failure is left.
        table.Llm.Embeddings = Embed();
        await WaitForVectorsAsync(table.Id, "the vectors after the outage");
        Assert.Equal(0, Failures(table.Id));
        Assert.Equal(0, App.Count("memory_vector_failures"));
    }

    [Fact]
    public async Task A_memory_that_keeps_failing_waits_twice_as_long_after_each_failure()
    {
        _app = NewApp(retryDelay: "00:00:00.200");
        var table = await PlayingAsync(RoundZero(("MILL-FACT: the old mill burned down long ago.", 6), ("POISON-FACT: a text this server refuses.", 5)),
            "Gulls cry.", "Rain falls.");
        bool Poisoned(JsonElement body) => body.GetProperty("input").EnumerateArray().Any(i => i.GetString()!.Contains("POISON", StringComparison.Ordinal));
        table.Llm.Embeddings = Route(Poisoned, HttpError(500, """{"error":{"message":"input is too large to process"}}"""), Embed());
        await Save(table, ProviderBody(table.Llm.BaseUrl));
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);

        // Alone in its batch after the first split, the memory is asked for again when due: after 0.2, 0.4, 0.8 s.
        await WaitUntilAsync(() => App.Scalar("SELECT COALESCE(MAX(f.attempts), 0) FROM memory_vector_failures f JOIN memories m ON m.id = f.memory_id "
            + "WHERE m.adventure_id = $id", table.Id) >= 4, "the fourth failure");
        var alone = table.Llm.EmbeddingRequests.Where(r => r.Body.GetProperty("input").GetArrayLength() == 1 && Poisoned(r.Body)).Select(r => r.At).ToList();
        var gaps = alone.Zip(alone.Skip(1), (a, b) => (b - a).TotalMilliseconds).ToList();
        output.WriteLine($"Gaps between the refused memory's calls: {string.Join(", ", gaps.Select(g => $"{g:F0} ms"))}");
        Assert.True(gaps.Count >= 3, string.Join(", ", gaps));
        Assert.True(gaps[1] >= 380 && gaps[2] >= 780, string.Join(", ", gaps));
        // The other memories have their vectors, and the provider was never backed off.
        Assert.Equal(MemoryCount(table.Id) - 1, Vectors(table.Id));
        Assert.False((await ProviderView(table)).TryGetProperty("embeddingError", out _));
    }
}

