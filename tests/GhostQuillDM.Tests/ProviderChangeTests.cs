using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// What deleting a provider does to the work that needs it (#90): its waiting LLM jobs end before they send anything, each as it would for an
/// adventure without a provider, and memory work waits, uncounted, until the host chooses another provider.
/// </summary>
public sealed class ProviderChangeTests : IAsyncDisposable
{
    /// <summary>The prompt of the admin's provider test that <see cref="Hold"/> keeps running, to occupy the provider's one slot.</summary>
    private const string HoldPrompt = "HOLD";

    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TestApp? _started;

    private TestApp App => _started ??= NewApp();

    private LlmJobQueue Queue => App.Services.GetRequiredService<LlmJobQueue>();

    /// <summary>The app on this test's data directory: a failed turn final job is retried quickly, and given up after its second failure.</summary>
    private TestApp NewApp(bool archivist = true, bool readsMemory = true) => new(
        dataDirectory: _directory,
        services: archivist ? null : TestApp.WithoutArchivist,
        settings: new Dictionary<string, string>
        {
            ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.020",
            ["GhostQuill:TurnFinalMaxAttempts"] = "2",
            ["GhostQuill:DmTurnReadsMemory"] = readsMemory ? "true" : "false",
            ["GhostQuill:EmbeddingSweepInterval"] = "00:00:00.200",
        });

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }
        _started?.Dispose();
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

    /// <summary>
    /// A started adventure in round 1's player phase (bob plays Mira), on a provider that runs one call at a time; the DM answers with the bible, the
    /// opening, then <paramref name="turns"/>.
    /// </summary>
    private async Task<Table> Playing(bool hostPlays = false, params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(App, Route(IsHold, Stream(Delta("Held."), _release.Task, Finish(), "[DONE]"),
            Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), .. turns])), maxParallel: 1);
        _servers.Add(table);
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static bool IsHold(System.Text.Json.JsonElement body) => body.GetProperty("messages")[0].GetProperty("content").GetString() == HoldPrompt;

    /// <summary>Occupies the provider's one slot with a provider test that runs until <see cref="_release"/>; its events, once it has ended.</summary>
    private static async Task<Task<List<SseEvent>>> Hold(Table table)
    {
        var test = table.Admin.GetAsync($"/api/admin/providers/{table.ProviderId}/test-stream?prompt={HoldPrompt}");
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Any(r => IsHold(r.Body)), "the slot to be taken");
        return Events(test);

        static async Task<List<SseEvent>> Events(Task<HttpResponseMessage> response) => await (await response).ReadEvents();
    }

    private Task WaitForQueued(Table table, int jobs, bool embeddings = false) =>
        PlayEvents.WaitUntilAsync(() => Queue.QueuedCount(table.ProviderId, embeddings) == jobs, $"{jobs} waiting job(s)");

    private static async Task DeleteProvider(Table table) =>
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/providers/{table.ProviderId}")).StatusCode);

    /// <summary>A second provider, on a server of its own.</summary>
    private async Task<(FakeLlmServer Llm, long Id)> NewProvider(Table table, string? embeddingModel = null)
    {
        var llm = await StartAsync(Reply("The new provider speaks."));
        _servers.Add(llm);
        var created = await table.Admin.PostAsJsonAsync("/api/admin/providers", new
        {
            name = "other", baseUrl = llm.BaseUrl, narrationModel = "fake-7b", embeddingModel, embeddingDimension = embeddingModel is null ? (int?)null : 768,
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (llm, (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id);
    }

    private static async Task Choose(Table table, long providerId, HttpClient? host = null) => Assert.Equal(HttpStatusCode.OK,
        (await (host ?? table.Alice).PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId })).StatusCode);

    private static ArchivistJobRow Job(MemoryViewRow memory, int round) => memory.Jobs.Single(j => j.Round == round);

    // ---- 2. Waiting calls of a deleted provider ----

    [Fact]
    public async Task A_dm_turn_waiting_for_a_deleted_provider_fails_with_no_provider_and_the_host_retries_it_on_another()
    {
        _started = NewApp(archivist: false);
        var table = await Playing();
        var held = await Hold(table);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await WaitForQueued(table, 1);

        await DeleteProvider(table);

        Assert.Equal("no_provider", (await table.WaitForPhaseAsync(1, "failed")).Error);
        Assert.Equal(0, Queue.QueuedCount(table.ProviderId));
        // The call that was running finishes.
        _release.SetResult();
        Assert.Equal("done", (await held)[^1].Type);

        // The new provider runs none of the old jobs, and has its own slots.
        var (other, otherId) = await NewProvider(table);
        Assert.Empty(other.Requests);
        await Choose(table, otherId);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Single(other.Requests);
        // The bible, the opening and the held test: the waiting turn never reached the deleted provider.
        Assert.Equal(3, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task A_dm_turn_waiting_for_the_archivist_of_a_deleted_provider_fails_at_once_and_the_memory_work_waits()
    {
        var table = await Playing();
        await Hold(table);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        // The opening's Archivist pass, and the job that lifts it while the turn waits for it.
        await WaitForQueued(table, 2);

        await DeleteProvider(table);

        Assert.Equal("no_provider", (await table.WaitForPhaseAsync(1, "failed")).Error);
        var waiting = await table.Admin.WaitForMemoryAsync(table.Id, m => Job(m, 0).WaitingForProvider, "the Archivist's job to wait for a provider");
        Assert.Equal(("pending", 0, "no_provider"), (Job(waiting, 0).State, Job(waiting, 0).Attempts, Job(waiting, 0).Error));

        var (other, otherId) = await NewProvider(table);
        await Choose(table, otherId);
        var archived = await table.Admin.WaitForArchivedAsync(table.Id, 0);
        Assert.Equal(("done", 1, false), (Job(archived, 0).State, Job(archived, 0).Attempts, Job(archived, 0).WaitingForProvider));
        Assert.Single(other.ArchivistRequests);
        Assert.Empty(table.Llm.ArchivistRequests);
    }

    [Fact]
    public async Task An_action_waiting_to_be_condensed_by_a_deleted_provider_falls_back_and_the_round_goes_on()
    {
        _started = NewApp(archivist: false);
        var table = await Playing(hostPlays: true);
        var limit = (await table.Round(table.Bob)).ActionReadLimit!.Value;
        await Hold(table);
        await table.ActOk(table.Bob, 1, "MIRA-BEGIN " + new string('x', limit + 500));
        await WaitForQueued(table, 1);

        await DeleteProvider(table);

        Assert.Equal("no_provider", (await table.WaitForCondensedAsync(table.Bob, "failed")).MyAction!.Condensed!.Error);
        Assert.Empty(table.CondenseRequests);
        var (other, otherId) = await NewProvider(table);
        await Choose(table, otherId);
        await table.ActOk(table.Alice, 1, "Corin acts.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Contains("MIRA-BEGIN", Assert.Single(other.Requests).Body.GetRawText());
    }

    [Fact]
    public async Task Waiting_embeddings_calls_of_a_deleted_provider_end_and_the_memories_get_their_vectors_from_the_next_one()
    {
        var table = await Playing();
        (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", new
        {
            name = "fake", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b", maxParallel = 1, embeddingModel = "nomic-embed", embeddingDimension = 768,
        })).EnsureSuccessStatusCode();
        table.Llm.Embeddings = Embed(holdUntil: _release.Task);
        async Task<EmbeddingTestRow> Test() => (await (await table.Admin.PostAsync($"/api/admin/providers/{table.ProviderId}/test-embeddings", null))
            .Content.ReadFromJsonAsync<EmbeddingTestRow>())!;
        var running = Test();
        await PlayEvents.WaitUntilAsync(() => table.Llm.EmbeddingRequests.Count == 1, "the embeddings slot to be taken");
        var waiting = Test();
        await WaitForQueued(table, 1, embeddings: true);
        // Round 0 is archived, so its memory waits to be embedded in the background too.
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await WaitForQueued(table, 2, embeddings: true);

        await DeleteProvider(table);

        Assert.Equal("no_provider", (await waiting).Error);
        _release.SetResult();
        Assert.Null((await running).Error);
        var (other, otherId) = await NewProvider(table, embeddingModel: "nomic-embed");
        await Choose(table, otherId);
        await PlayEvents.WaitUntilAsync(() => App.Scalar($"SELECT COUNT(*) FROM memory_vectors WHERE provider_id = {otherId}") > 0, "the memory's vector");
        Assert.NotEmpty(other.EmbeddingRequests);
        Assert.Single(table.Llm.EmbeddingRequests);
    }

    [Fact]
    public async Task A_memory_pass_still_waiting_on_the_provider_the_host_replaced_runs_on_the_new_one_when_the_old_one_is_deleted()
    {
        _started = NewApp(readsMemory: false);
        var table = await Playing(turns: Reply("Round one."));
        // Without the wait for memory the pass gives way to round 1's turn, then waits in the queue behind the held test.
        table.Llm.Archivist = Completion("unused");
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        await table.Admin.WaitForMemoryAsync(table.Id, m => Job(m, 0).State == "failed", "round 0's job to be given up");
        await Hold(table);
        var before = table.Llm.ArchivistRequests.Count;
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PostAsJsonAsync($"/api/admin/adventures/{table.Id}/memory/rebuild", new { })).StatusCode);
        await WaitForQueued(table, 1);
        var (other, otherId) = await NewProvider(table);
        await Choose(table, otherId);

        await DeleteProvider(table);

        var archived = await table.Admin.WaitForArchivedAsync(table.Id, 0);
        Assert.Equal(1, Job(archived, 0).Attempts);
        Assert.Single(other.ArchivistRequests);
        Assert.Equal(before, table.Llm.ArchivistRequests.Count);
    }

    [Fact]
    public async Task A_provider_never_gets_the_id_of_one_deleted_while_the_server_runs()
    {
        var (admin, _) = await App.Admin();
        async Task<long> Create()
        {
            var created = await admin.PostAsJsonAsync("/api/admin/providers", new { name = "box", baseUrl = "http://127.0.0.1:1/v1", narrationModel = "m" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        }
        async Task<HttpStatusCode> Delete(long id) => (await admin.DeleteAsync($"/api/admin/providers/{id}")).StatusCode;

        var first = await Create();
        var second = await Create();
        Assert.Equal(HttpStatusCode.NoContent, await Delete(second));
        // An id no provider has changes nothing, however large.
        Assert.Equal(HttpStatusCode.NotFound, await Delete(long.MaxValue));
        var third = await Create();
        Assert.Equal(HttpStatusCode.NoContent, await Delete(third));
        Assert.Equal(HttpStatusCode.NoContent, await Delete(first));

        Assert.Equal(4, new[] { first, second, third, await Create() }.Distinct().Count());
    }

    // ---- 3. Memory work without a provider ----

    [Fact]
    public async Task Memory_jobs_wait_uncounted_for_a_provider_across_a_restart_and_then_run_in_round_order()
    {
        _started = NewApp(readsMemory: false);
        var table = await Playing(turns: [Reply("Round one."), Reply("Round two.")]);
        // Round 0's pass runs until the provider is gone; then its server fails it: one counted failure of the two allowed.
        table.Llm.Archivist = async context =>
        {
            await _release.Task;
            await HttpError(500, "boom")(context);
        };
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira acts again.");
        await table.WaitForPhaseAsync(3, "players");
        // The pass that round 2's turn stopped (its try does not count) has run again after it.
        await PlayEvents.WaitUntilAsync(() => table.Llm.ArchivistRequests.Any(r => r.At > table.DmRequests[^1].At), "round 0's pass to run");
        await DeleteProvider(table);
        _release.SetResult();

        var waiting = await table.Admin.WaitForMemoryAsync(table.Id, m => Job(m, 0).WaitingForProvider, "round 0's job to wait for a provider");
        Assert.Equal(("pending", 1, "no_provider", null), (Job(waiting, 0).State, Job(waiting, 0).Attempts, Job(waiting, 0).Error, Job(waiting, 0).NextAttemptAt));
        // Round 1's job waits for round 0's.
        Assert.Equal(("pending", 0, null), (Job(waiting, 1).State, Job(waiting, 1).Attempts, Job(waiting, 1).Error));

        _started.Dispose();
        _started = NewApp(readsMemory: false);
        var admin = App.Browser();
        (await admin.Login("admin")).EnsureSuccessStatusCode();
        var alice = App.Browser();
        (await alice.Login("alice")).EnsureSuccessStatusCode();
        var finality = App.Services.GetRequiredService<TurnFinality>();
        await PlayEvents.WaitUntilAsync(() => finality.PassCount > 0, "the pass after the start");
        await RunPasses(finality, table.Id, 3);
        var restarted = await admin.MemoryOk(table.Id);
        Assert.Equal((true, "pending", 1), (Job(restarted, 0).WaitingForProvider, Job(restarted, 0).State, Job(restarted, 0).Attempts));

        var (other, otherId) = await NewProvider(new Table(App, table.Llm, table.Id, admin, alice, table.AliceMe, table.Bob, table.BobMe, table.ProviderId));
        await Choose(table, otherId, alice);

        var archived = await admin.WaitForArchivedAsync(table.Id, 1);
        Assert.Equal([("done", 2), ("done", 1)], new[] { Job(archived, 0), Job(archived, 1) }.Select(j => (j.State, j.Attempts)));
        Assert.Equal([true, false], other.ArchivistRequests.Select(r => UserOf(r).Contains("Round 0.", StringComparison.Ordinal)));
    }

    /// <summary>Runs <paramref name="count"/> dispatcher passes of the adventure, one after another.</summary>
    private async Task RunPasses(TurnFinality finality, long adventureId, int count)
    {
        var commands = App.Services.GetRequiredService<Adventures.AdventureCommandQueue>();
        for (var i = 0; i < count; i++)
        {
            await commands.RunAsync(adventureId, () => finality.RunDueAsync(adventureId));
        }
    }

    [Fact]
    public async Task A_chapter_close_waits_for_a_provider_like_the_archivist()
    {
        var table = await Playing(turns: [Reply("Round one."), Reply("Round two.")]);
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = 2 })).EnsureSuccessStatusCode();
        table.Llm.Chapter = async context =>
        {
            await _release.Task;
            await HttpError(500, "boom")(context);
        };
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        // Bob's action makes round 1 final: with the opening it is a chapter of two rounds.
        await table.ActOk(table.Bob, 2, "Mira acts again.");
        await PlayEvents.WaitUntilAsync(() => table.Llm.ChapterRequests.Count == 1, "the chapter's close to run");
        await DeleteProvider(table);
        _release.SetResult();

        ArchivistJobRow Close(MemoryViewRow memory) => memory.ChapterJobs!.Single(j => j.Round == 1);
        var waiting = await table.Admin.WaitForMemoryAsync(table.Id, m => Close(m).WaitingForProvider, "the chapter's close to wait for a provider");
        Assert.Equal(("pending", 1), (Close(waiting).State, Close(waiting).Attempts));
        var (_, otherId) = await NewProvider(table);
        await Choose(table, otherId);

        var closed = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Chapters!.Count == 1, "the chapter to close");
        Assert.Equal("done", Close(closed).State);
    }

    [Fact]
    public async Task In_a_finished_adventure_no_provider_counts_as_a_failure_so_an_admin_can_skip_the_job()
    {
        var table = await Playing();
        await DeleteProvider(table);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(1, "failed");
        await table.Admin.WaitForMemoryAsync(table.Id, m => Job(m, 0).WaitingForProvider, "round 0's job to wait for a provider");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        var givenUp = await table.Admin.WaitForMemoryAsync(table.Id, m => Job(m, 0).State == "failed", "round 0's job to be given up");
        Assert.Equal((2, "no_provider", false), (Job(givenUp, 0).Attempts, Job(givenUp, 0).Error, Job(givenUp, 0).WaitingForProvider));
        var id = App.Scalar("SELECT id FROM turn_final_jobs WHERE hook = 'archivist' AND round = 0");
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{id}/skip", null)).StatusCode);
        Assert.Equal("skipped", Job(await table.Admin.MemoryOk(table.Id), 0).State);
    }
}
