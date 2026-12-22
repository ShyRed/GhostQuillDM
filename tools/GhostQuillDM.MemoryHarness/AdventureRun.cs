using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static GhostQuillDM.MemoryHarness.Text;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// One model playing one script on a fresh server (<see cref="HarnessHost"/>), through the server's HTTP API as its users would:
/// <list type="number">
/// <item>The host signs up (the first user, an admin), adds the provider (one call at a time) and sets the adventure up; one player per character
/// joins and builds it; the host starts the adventure, and the campaign bible and the opening are written.</item>
/// <item>Each round, every player first rolls the checks the DM asked of their character, then submits the scripted action; the turn starts once
/// everyone has acted (the host starts it when a character holds back), and the run waits until it is stored. A failed turn is retried by the host
/// twice. The host then adds the round's <see cref="ScriptRound.NarrationAppend"/> to the turn by an edit, keeping its tag lines as the host's UI
/// does, and ends the chapter if the script says so. Every turn becomes final with the next round's first action or roll, so the Archivist and the
/// chapters run as in play.</item>
/// <item>After a round with probes, the run waits until the memory work has settled (<see cref="SettleAsync"/>), then asks each probe
/// (<see cref="ProbeAsync"/>).</item>
/// <item>After the last round it lets the memory settle once more, stops the server (which writes the call log), reads the memory, the turns and the
/// call log from its database (<see cref="MemoryScan"/>), and scrubs the provider's keys from the data (<see cref="KeyScrub"/>).</item>
/// </list>
/// Whatever stops a run (a refusal, a wait in vain, an unexpected error, Ctrl+C), its report is made of what it got so far, with the reason.
/// </summary>
internal sealed class AdventureRun(HarnessOptions options, string model, AdventureScript script, string dataDirectory, TextWriter log)
{
    /// <summary>How often the run looks whether what it waits for has happened.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>What every wait for the server's own bounded work allows beyond those bounds.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);

    /// <summary>The host retries a failed DM turn this many times before the run gives up.</summary>
    private const int TurnRetries = 2;

    private readonly List<string> _warnings = [];

    /// <summary>Whether a wait for the memory work has run out in this run.</summary>
    private bool _settleRanOut;

    /// <summary>Whether the embeddings endpoint was reported failing (warned once).</summary>
    private bool _embeddingsFailed;

    private string UtilityModel => options.UtilityModel ?? model;

    /// <summary>The run's users (the host, and each character's player by the character's name) and its adventure and provider.</summary>
    private sealed record RunUsers(ServerApi Host, Dictionary<string, ServerApi> Players, long AdventureId, long ProviderId);

    /// <summary>
    /// How long the run waits for the server's work, from the server's own bounds (<see cref="GhostQuillOptions"/>): a DM turn may wait for the
    /// Archivist (<see cref="HarnessOptions.TurnTimeout"/>), then make its call and one automatic retry and, for a broken tag line, the tag extraction,
    /// each up to the call cap after the retry delay, and may first queue behind a background call of the provider (one call at a time); the start
    /// makes two such turns' calls (the bible and the opening); a probe makes one call, perhaps after a queued one. The memory work may take as long
    /// to settle as a job whose every try runs to the call cap (<see cref="GivingUp"/>), unless <see cref="HarnessOptions.SettleTimeout"/> says otherwise;
    /// once that has run out, the later waits of the run are for about one try (<see cref="SettleAgain"/>), so a hanging model costs hours, not a day.
    /// </summary>
    internal sealed record Waits(TimeSpan Turn, TimeSpan Opening, TimeSpan Probe, TimeSpan Settle, TimeSpan SettleAgain)
    {
        /// <summary>The waits for the harness's options and the server's own bounds.</summary>
        public static Waits Of(HarnessOptions options, GhostQuillOptions server)
        {
            var call = server.LlmCallTimeout + server.LlmRetryDelay;
            var settle = options.SettleTimeout ?? (GivingUp(server) + Margin);
            var again = options.SettleAgainTimeout ?? (server.LlmCallTimeout + Margin);
            return new Waits(options.TurnTimeout + (4 * call) + Margin, (6 * call) + Margin, (2 * call) + Margin,
                settle, again < settle ? again : settle);
        }

        /// <summary>
        /// How long a turn-final job takes until the server gives it up when every try runs to the call cap: a timeout ends the try, so each is one
        /// call, with the retry delay between two, doubling.
        /// </summary>
        private static TimeSpan GivingUp(GhostQuillOptions server)
        {
            var tries = Math.Max(1, server.TurnFinalMaxAttempts);
            return (tries * server.LlmCallTimeout) + (server.TurnFinalRetryDelay * (Math.Pow(2, tries - 1) - 1));
        }
    }

    /// <summary>Plays the script and reports it; <paramref name="reportFolder"/> is where the report goes, for the data folder's relative path.</summary>
    public async Task<RunReport> RunAsync(string reportFolder, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var rounds = script.Rounds.Take(options.MaxRounds ?? int.MaxValue).ToList();
        var checkpoints = new List<CheckpointReport>();
        long adventureId = 0;
        var played = 0;
        string? error = null;
        var host = new HarnessHost(dataDirectory, options.TurnTimeout, options.FinalRetryDelay, log);
        await using (host)
        {
            try
            {
                var waits = Waits.Of(options, host.Services.GetRequiredService<IOptions<GhostQuillOptions>>().Value);
                var users = await SetUpAsync(host, waits, ct);
                adventureId = users.AdventureId;
                foreach (var round in rounds)
                {
                    await PlayRoundAsync(host, users, round, waits, ct);
                    played = round.Round;
                    log.WriteLine(Invariant($"  {model} {script.Language}: round {round.Round}/{rounds.Count} done after {clock.Elapsed:hh\\:mm\\:ss}."));
                    if (script.Probes.Where(p => p.After.Contains(round.Round)).ToList() is { Count: > 0 } probes)
                    {
                        checkpoints.Add(await CheckpointAsync(host, users, round.Round, probes, waits, ct));
                    }
                }
                await SettleAsync(host, users, Invariant($"the end of the run after round {played}"), waits, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                error = "Cancelled.";
                log.WriteLine($"  {model} {script.Language}: cancelled.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Anything else ends this run only: its report says why, and the other runs go on.
                error = ex is HarnessException or TimeoutException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                log.WriteLine($"  {model} {script.Language}: stopped: {error}");
            }
        }
        // The server is stopped: its call log is written, and nothing holds the database any more. What it holds is read whatever stopped the run,
        // then the keys are scrubbed; a failure of either is the run's (its report says so), never the harness's.
        SqliteConnection.ClearAllPools();
        var scan = MemoryScan.Empty;
        try
        {
            if (adventureId > 0 && File.Exists(host.DatabasePath))
            {
                scan = await MemoryScan.ReadAsync(host.DatabasePath, adventureId, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            error ??= $"Reading the run's memory failed: {ex.GetType().Name}: {ex.Message}";
        }
        try
        {
            await KeyScrub.ScrubAsync(dataDirectory, CancellationToken.None);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Warn($"Scrubbing the provider's keys from the run's data failed ({ex.GetType().Name}: {ex.Message}); its keys were in memory only, but delete the "
                + "run's data folder before sharing it.");
        }
        var answers = checkpoints.SelectMany(c => c.Probes.Where(p => p.Error is null).Select(p => new StoryText(TextKinds.ProbeAnswer, c.Round, false, p.Answer)));
        var planted = rounds.Where(r => r.NarrationAppend is { Length: > 0 }).ToDictionary(r => r.Round, r => r.NarrationAppend!);
        return new RunReport(model, UtilityModel, script.Language, script.Id, rounds.Count, played, Math.Round(clock.Elapsed.TotalSeconds, 1), error,
            checkpoints.Count == 0 ? null : checkpoints.Average(c => c.Score), checkpoints,
            [.. (script.Secrets ?? []).Select(s => SecretCheck.Check(s, scan.Texts, planted, script.Language))],
            DriftCheck.Check([.. scan.Texts, .. answers], script.Language), scan.Counts, scan.Usage, scan.AnsweringModels,
            Path.GetRelativePath(reportFolder, dataDirectory).Replace('\\', '/'), [.. _warnings]);
    }

    private async Task<RunUsers> SetUpAsync(HarnessHost host, Waits waits, CancellationToken ct)
    {
        // The run's users are its own, on its own server; their password is never shown or stored outside the server.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var admin = new ServerApi(host.Browser(), "host");
        await admin.PostAsync("/api/auth/register", Register("host", password), ct);
        var provider = await admin.PostAsync("/api/admin/providers", new JsonObject
        {
            ["name"] = "harness",
            ["baseUrl"] = options.BaseUrl,
            ["apiKey"] = options.ApiKey,
            ["narrationModel"] = model,
            ["utilityModel"] = UtilityModel,
            ["contextSize"] = options.ContextSize,
            ["utilityContextSize"] = options.UtilityContextSize,
            // Gentle on a local server: one call at a time, the DM's and the Archivist's alike.
            ["maxParallel"] = 1,
            ["embeddingModel"] = options.EmbeddingModel,
            ["embeddingDimension"] = options.EmbeddingDimension,
            ["embeddingPrefix"] = options.EmbeddingPrefix,
            ["embeddingBaseUrl"] = options.EmbeddingBaseUrl,
            ["embeddingApiKey"] = options.EmbeddingApiKey,
        }, ct);
        var providerId = Id(provider);
        var created = await admin.PostAsync("/api/adventures", new JsonObject { ["title"] = script.Title, ["language"] = script.Language }, ct);
        var adventureId = Id(created);
        await admin.PutAsync($"/api/adventures/{adventureId}", new JsonObject
        {
            ["title"] = script.Title,
            ["premise"] = script.Premise,
            ["genre"] = script.Genre,
            ["tone"] = script.Tone,
            ["lines"] = script.Lines,
            ["veils"] = script.Veils,
            ["providerId"] = providerId,
            ["deathMode"] = "heroic",
            ["attributes"] = new JsonArray([.. script.Attributes.Select(a => JsonValue.Create(a))]),
            ["attributeMin"] = script.AttributeMin,
            ["attributeMax"] = script.AttributeMax,
            ["maxPlayers"] = script.Characters.Count,
            ["maxHp"] = script.MaxHp,
        }, ct);
        var code = created["inviteCode"]?.GetValue<string>() ?? throw new HarnessException("The new adventure has no invite code.");
        var players = new Dictionary<string, ServerApi>(StringComparer.OrdinalIgnoreCase);
        foreach (var (character, index) in script.Characters.Select((c, i) => (c, i + 1)))
        {
            var username = Invariant($"player{index}");
            var player = new ServerApi(host.Browser(), username);
            var me = await player.PostAsync("/api/auth/register", Register(username, password), ct);
            await admin.PostAsync($"/api/admin/users/{Id(me)}/unlock", null, ct);
            await player.PostAsync("/api/adventures/join", new JsonObject { ["code"] = code }, ct);
            await admin.PostAsync($"/api/adventures/{adventureId}/join-requests/{Id(me)}/approve", null, ct);
            await player.PostAsync($"/api/adventures/{adventureId}/characters", new JsonObject
            {
                ["name"] = character.Name,
                ["concept"] = character.Concept,
                ["appearance"] = character.Appearance,
                ["background"] = character.Background,
                ["attributes"] = new JsonArray([.. script.Attributes.Select(a => new JsonObject { ["name"] = a, ["value"] = character.Attributes[a] })]),
            }, ct);
            players[character.Name] = player;
        }
        await admin.PostAsync($"/api/adventures/{adventureId}/start", null, ct);
        var users = new RunUsers(admin, players, adventureId, providerId);
        await WaitAsync(async () =>
        {
            if ((await admin.GetAsync($"/api/adventures/{adventureId}", ct))["state"]?.GetValue<string>() == "setup")
            {
                throw new HarnessException("The start failed (the campaign bible or the opening); the adventure is back in Setup. See the call log in the run's data.");
            }
            return await RoundAsync(users, ct) is { Round: >= 1, Phase: Phases.Players };
        }, waits.Opening, "the campaign bible and the opening", ct);
        return users;
    }

    private static JsonObject Register(string username, string password) =>
        new() { ["username"] = username, ["password"] = password, ["uiLanguage"] = "en" };

    private async Task PlayRoundAsync(HarnessHost host, RunUsers users, ScriptRound round, Waits waits, CancellationToken ct)
    {
        var id = users.AdventureId;
        foreach (var (name, player) in users.Players)
        {
            await RollAsync(player, id, round.Round, ct);
            if (round.Actions.TryGetValue(name, out var text))
            {
                await ActAsync(player, id, round.Round, name, text, ct);
            }
        }
        for (var tries = 0; ; tries++)
        {
            if (await RoundAsync(users, ct) is { Phase: Phases.Players or Phases.Failed } open && open.Round == round.Round)
            {
                // Someone held back (or the turn failed): the host starts the turn.
                await users.Host.PostAsync($"/api/adventures/{id}/turn", new JsonObject { ["round"] = round.Round }, ct);
            }
            var settled = await WaitForAsync(async () => await RoundAsync(users, ct) is var r && Settled(r, round.Round) ? r : null,
                waits.Turn, Invariant($"the DM turn of round {round.Round}"), ct);
            if (settled.Phase == Phases.Players)
            {
                break;
            }
            if (tries >= TurnRetries)
            {
                throw new HarnessException(Invariant($"The DM turn of round {round.Round} failed {tries + 1} times, last with {settled.Error ?? "no error code"}."));
            }
            log.WriteLine(Invariant($"  {model} {script.Language}: the DM turn of round {round.Round} failed ({settled.Error}); the host retries it."));
        }
        if (round.NarrationAppend is { Length: > 0 } append)
        {
            var window = (await RoundAsync(users, ct)).EditWindow ?? throw new HarnessException(Invariant($"Round {round.Round}'s DM turn has no edit window."));
            await users.Host.PutAsync($"/api/adventures/{id}/turn",
                new JsonObject { ["round"] = round.Round, ["attempt"] = window.Attempt, ["text"] = Edited(TurnText(host, id, round.Round), append, window.Mechanics) }, ct);
        }
        if (round.EndChapter)
        {
            try
            {
                await users.Host.PostAsync($"/api/adventures/{id}/chapter/end", null, ct);
            }
            catch (HarnessException ex) when (ex.Code == Memory.MemoryErrors.ChapterJustStarted)
            {
                // A chapter closed just before (the Archivist saw a scene end): the open one has no final round to end with yet.
                log.WriteLine(Invariant($"  {model} {script.Language}: the chapter just started; the host does not end it after round {round.Round}."));
            }
        }
    }

    /// <summary>
    /// The host's edit of a DM turn: its narration, the planted text, then its tag lines (the edit window's mechanics), joined as the host's UI joins
    /// them, so the edit keeps every check, damage, condition and item the DM gave.
    /// </summary>
    internal static string Edited(string narration, string append, string? mechanics) =>
        string.Join("\n\n", new[] { narration, append, mechanics }.Where(part => !string.IsNullOrWhiteSpace(part)));

    /// <summary>Whether round <paramref name="round"/>'s DM turn has settled: stored (the next round's player phase is open), or failed.</summary>
    private static bool Settled(RoundView view, int round)
    {
        var stored = view.Round == round + 1 && view.Phase == Phases.Players;
        var failed = view.Round == round && view.Phase == Phases.Failed;
        return stored || failed;
    }

    /// <summary>Rolls every check the DM asked of the player's character, as a player presses Roll before acting.</summary>
    private static async Task RollAsync(ServerApi player, long id, int round, CancellationToken ct)
    {
        var view = await player.GetAsync($"/api/adventures/{id}/round", ct);
        var unrolled = (view["myChecks"]?.AsArray() ?? []).Where(c => c?["roll"] is null).Select(c => c?["id"]?.GetValue<string>()).OfType<string>().ToList();
        foreach (var check in unrolled)
        {
            await player.PostAsync($"/api/adventures/{id}/roll", new JsonObject { ["round"] = round, ["check"] = check }, ct);
        }
    }

    /// <summary>Submits the action; a character that is Down or dead cannot act and holds back.</summary>
    private async Task ActAsync(ServerApi player, long id, int round, string name, string text, CancellationToken ct)
    {
        try
        {
            await player.PutAsync($"/api/adventures/{id}/action", new JsonObject { ["round"] = round, ["text"] = text }, ct);
        }
        catch (HarnessException ex) when (ex.Code is PlayErrors.CharacterDown or PlayErrors.CharacterDead)
        {
            log.WriteLine(Invariant($"  {model} {script.Language}: {name} cannot act in round {round} ({ex.Code}) and holds back."));
        }
    }

    private async Task<CheckpointReport> CheckpointAsync(HarnessHost host, RunUsers users, int round, IReadOnlyList<ScriptProbe> probes, Waits waits,
        CancellationToken ct)
    {
        var settled = await SettleAsync(host, users, Invariant($"the probes after round {round}"), waits, ct);
        var reports = new List<ProbeReport>();
        foreach (var probe in probes)
        {
            reports.Add(await ProbeAsync(host, users, round, probe, waits, ct));
        }
        var checkpoint = new CheckpointReport(round, reports.Average(r => r.Score), AskedEarly: !settled, reports);
        log.WriteLine(Invariant($"  {model} {script.Language}: probes after round {round}: {checkpoint.Score * 100:0}%."));
        return checkpoint;
    }

    /// <summary>
    /// Asks one probe after round <paramref name="round"/> (docs/memory-harness.md): the prompt is the DM turn of the next round as the server would
    /// build it now (<see cref="PlayService.TurnInputAsync"/>, with every character holding back and the round's check requests, none rolled yet),
    /// reading the memory a turn reads (<see cref="TurnRunner.WithMemoryAsync"/>) for what the turn is about plus the question, built within the same
    /// budgets (<see cref="DmPrompts.TryPlan(TurnInput)"/>); the probe's instruction (<see cref="ProbePrompt"/>) follows the turn's own in its last
    /// message, and comes out of the reply's reserve, so prompt and reply still fit the context the turn was planned for. The call goes through the
    /// DM's own call path (<see cref="DmWork.GenerateAsync"/>), so the call log records it (<see cref="LlmPurposes.MemoryProbe"/>, which never
    /// calibrates).
    /// </summary>
    private async Task<ProbeReport> ProbeAsync(HarnessHost host, RunUsers users, int round, ScriptProbe probe, Waits waits, CancellationToken ct)
    {
        var services = host.Services;
        var adventure = await services.GetRequiredService<AdventureStore>().GetAsync(users.AdventureId, ct)
            ?? throw new HarnessException("The adventure is gone.");
        var next = round + 1;
        var checks = await services.GetRequiredService<RoundStore>().CheckOutcomesAsync(users.AdventureId, next, ct);
        var input = await services.GetRequiredService<PlayService>().TurnInputAsync(adventure, next, [], checks, ct);
        input = input with { Actions = [.. input.Adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, HoldingBack: true, Text: ""))] };
        input = await services.GetRequiredService<TurnRunner>().WithMemoryAsync(users.AdventureId, input, [probe.Question, .. TurnRunner.Actions(input)], ct);
        if (DmPrompts.TryPlan(input) is not { } plan)
        {
            return Failed(probe, TurnErrors.ContextTooSmall, 0);
        }
        var instruction = ProbePrompt.Instruction(script.ProbeInstruction, probe.Question);
        var replyTokens = ProbePrompt.ReplyTokens(input, instruction);
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(waits.Probe);
        var reply = await services.GetRequiredService<DmWork>().GenerateAsync(users.ProviderId, new LlmCallInfo(LlmPurposes.MemoryProbe, users.AdventureId, next),
            ProbePrompt.With(plan.Messages, instruction), null, timeout.Token, replyTokens);
        var latency = clock.ElapsedMilliseconds;
        if (reply is null)
        {
            ct.ThrowIfCancellationRequested();
            return Failed(probe, LlmErrors.Timeout, latency);
        }
        if (reply.Error is { } error)
        {
            return Failed(probe, error, latency);
        }
        var answer = MechanicalTags.Parse(reply.Text).Narration.Trim();
        var score = ProbeScoring.Score(answer, probe.Expect, script.Language);
        return new ProbeReport(probe.Id, probe.Question, answer, score.Score, [.. score.Matched], [.. score.Missing], null, latency);
    }

    private static ProbeReport Failed(ScriptProbe probe, string error, long latency) =>
        new(probe.Id, probe.Question, "", 0, [], [.. probe.Expect.Select(g => g[0])], error, latency);

    /// <summary>
    /// Waits until the memory work has settled before <paramref name="what"/>: no turn-final job of the adventure is pending or running, and with an
    /// embeddings endpoint every memory has its vector or a recorded failure, unless the endpoint itself fails (the provider reports its newest
    /// failure): then the memories it cannot embed are not waited for, and the report warns once. A job the server gave up (its hook failed on every try: an Archivist reply
    /// that never validates) is skipped by the host's admin, as an admin would, so the later rounds go ahead; that round's work never happens, which
    /// the report's warnings say. Work that has not settled within <see cref="Waits.Settle"/> is a warning too, and the run goes on:
    /// its later waits are short (<see cref="Waits.SettleAgain"/>), but the work goes on meanwhile. Returns whether it has settled.
    /// </summary>
    private async Task<bool> SettleAsync(HarnessHost host, RunUsers users, string what, Waits waits, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var skipped = new HashSet<long>();
        var unsettled = (Jobs: 0L, Vectors: 0L);
        var wait = _settleRanOut ? waits.SettleAgain : waits.Settle;
        while (clock.Elapsed < wait)
        {
            var jobs = await users.Host.GetAsync("/api/admin/turn-final-jobs", ct);
            foreach (var job in (jobs as JsonArray ?? []).OfType<JsonObject>().Where(j => j["adventureId"]?.GetValue<long>() == users.AdventureId))
            {
                var id = Id(job);
                if (skipped.Add(id))
                {
                    await users.Host.PostAsync($"/api/admin/turn-final-jobs/{id}/skip", null, ct);
                    Warn(Invariant($"The {job["hook"]?.GetValue<string>()} job of round {job["round"]?.GetValue<int>()} was given up ({job["error"]?.GetValue<string>()}) and skipped: that round's work is missing from the memory."));
                }
            }
            unsettled = await UnsettledAsync(host, users.AdventureId, await EmbeddingsWorkAsync(users, ct), ct);
            if (unsettled is (0, 0))
            {
                return true;
            }
            if (unsettled.Vectors > 0)
            {
                // The embedder looks again now rather than at its next sweep, whatever woke it last: the run waits on nothing but the work itself.
                host.Services.GetRequiredService<Memory.MemoryEmbedder>().Kick();
            }
            await Task.Delay(PollInterval, ct);
        }
        _settleRanOut = true;
        Warn(Invariant($"The memory work had not settled after {wait.TotalMinutes:0.#} minutes before {what} ({unsettled.Jobs} turn-final jobs pending or running, {unsettled.Vectors} memories without a vector); the run went on."));
        return false;
    }

    /// <summary>
    /// Whether the run's embeddings are to be waited for: an endpoint is configured, and the provider reports no failure of it since its last
    /// success. A failing one is warned about once.
    /// </summary>
    private async Task<bool> EmbeddingsWorkAsync(RunUsers users, CancellationToken ct)
    {
        if (options.EmbeddingModel is null)
        {
            return false;
        }
        var providers = await users.Host.GetAsync("/api/admin/providers", ct);
        var failure = (providers as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(p => p["id"]?.GetValue<long>() == users.ProviderId)?["embeddingError"]
            ?.GetValue<string>();
        if (failure is null)
        {
            return true;
        }
        if (!_embeddingsFailed)
        {
            _embeddingsFailed = true;
            Warn(Invariant($"The embeddings endpoint failed ({failure}): memories without a vector were not waited for, and retrieval used the search for them."));
        }
        return false;
    }

    /// <summary>
    /// The adventure's turn-final jobs pending or running, and with <paramref name="vectors"/>, its memories with neither a vector nor a failure yet
    /// (none without).
    /// </summary>
    private static async Task<(long Jobs, long Vectors)> UnsettledAsync(HarnessHost host, long adventureId, bool vectors, CancellationToken ct)
    {
        await using var connection = await host.Services.GetRequiredService<Db>().OpenAsync(ct);
        await using var command = connection.Command("""
            SELECT (SELECT COUNT(*) FROM turn_final_jobs WHERE adventure_id = $id AND state IN ('pending', 'running')),
                   CASE WHEN $vectors THEN (SELECT COUNT(*) FROM memories m WHERE m.adventure_id = $id
                       AND NOT EXISTS (SELECT 1 FROM memory_vectors v WHERE v.memory_id = m.id)
                       AND NOT EXISTS (SELECT 1 FROM memory_vector_failures f WHERE f.memory_id = m.id)) ELSE 0 END
            """).With("$id", adventureId).With("$vectors", vectors);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private void Warn(string warning)
    {
        _warnings.Add(warning);
        log.WriteLine($"  {model} {script.Language}: {warning}");
    }

    /// <summary>The narration of the round's DM turn as the event log holds it now (its newest finished attempt, without its tag lines).</summary>
    private static string TurnText(HarnessHost host, long adventureId, int round)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = host.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.Command($"SELECT text FROM ({MemoryScan.NewestTurns}) WHERE number = $round").With("$id", adventureId).With("$round", round);
        return command.ExecuteScalar() as string ?? throw new HarnessException(Invariant($"Round {round} has no DM turn."));
    }

    private sealed record RoundView(int? Round, string Phase, string? Error, EditWindowRef? EditWindow);

    /// <summary>The host's view of the latest DM turn's edit window: its round, attempt and tag lines.</summary>
    private sealed record EditWindowRef(int Round, int Attempt, string? Mechanics);

    private static async Task<RoundView> RoundAsync(RunUsers users, CancellationToken ct)
    {
        var view = await users.Host.GetAsync($"/api/adventures/{users.AdventureId}/round", ct);
        var window = view["editWindow"];
        return new RoundView(view["round"]?.GetValue<int>(), view["phase"]?.GetValue<string>() ?? "", view["error"]?.GetValue<string>(),
            window is null ? null : new EditWindowRef(Number(window, "round"), Number(window, "attempt"), window["mechanics"]?.GetValue<string>()));
    }

    private static int Number(JsonNode node, string name) =>
        node[name]?.GetValue<int>() ?? throw new HarnessException($"The server's round view has no {name}.");

    private static long Id(JsonNode node) => node["id"]?.GetValue<long>() ?? throw new HarnessException("The server's reply has no id.");

    private static async Task WaitAsync(Func<Task<bool>> done, TimeSpan timeout, string what, CancellationToken ct) =>
        await WaitForAsync(async () => await done() ? new object() : null, timeout, what, ct);

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> attempt, TimeSpan timeout, string what, CancellationToken ct) where T : class
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (await attempt() is { } result)
            {
                return result;
            }
            if (deadline.Elapsed > timeout)
            {
                throw new TimeoutException(Invariant($"Waited {timeout.TotalMinutes:0.#} minutes in vain for {what}."));
            }
            await Task.Delay(PollInterval, ct);
        }
    }
}

/// <summary>
/// The probe's prompt: a DM turn's messages with the script's probe instruction (its question filled in) after the turn's instruction, in the same
/// last user message, so the roles still alternate as every chat template wants.
/// </summary>
public static class ProbePrompt
{
    /// <summary>The script's probe instruction with <paramref name="question"/> in place of its placeholder.</summary>
    public static string Instruction(string template, string question) => template.Replace(AdventureScript.QuestionPlaceholder, question, StringComparison.Ordinal);

    /// <summary>The turn's <paramref name="messages"/> with <paramref name="instruction"/> after the last one's text.</summary>
    public static IReadOnlyList<ChatMessage> With(IReadOnlyList<ChatMessage> messages, string instruction) =>
        messages.Count > 0 && messages[^1] is { Role: "user" } last
            ? [.. messages.Take(messages.Count - 1), last with { Content = last.Content + Separator + instruction }]
            : [.. messages, new ChatMessage("user", instruction)];

    /// <summary>
    /// The probe's reply cap: the turn's reply reserve less what the instruction costs by the turn's estimate of characters per token, so the prompt
    /// planned for the turn and the instruction still leave the reply its room within the context.
    /// </summary>
    public static int ReplyTokens(TurnInput turn, string instruction)
    {
        var perToken = turn.CharsPerToken ?? DmPrompts.CharsPerToken(turn.Adventure.Language);
        return Math.Max(1, turn.MaxTokens - (int)Math.Ceiling(DmPrompts.Length(Separator + instruction) / perToken));
    }

    private const string Separator = "\n\n";
}
