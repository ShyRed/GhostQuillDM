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

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// One model playing one script on a fresh server (<see cref="HarnessHost"/>), through the server's HTTP API as its users would:
/// <list type="number">
/// <item>The host signs up (the first user, an admin), adds the provider (one call at a time) and sets the adventure up; one player per character
/// joins and builds it; the host starts the adventure, and the campaign bible and the opening are written.</item>
/// <item>Each round, every player first rolls the checks the DM asked of their character, then submits the scripted action; the turn starts once
/// everyone has acted (the host starts it when a character holds back), and the run waits until it is stored. A failed turn is retried by the host
/// twice. The host then adds the round's <see cref="ScriptRound.NarrationAppend"/> to the turn by an edit, and ends the chapter if the script says so.
/// Every turn becomes final with the next round's first action or roll, so the Archivist and the chapters run as in play.</item>
/// <item>After a round with probes, the run waits until the turn-final jobs of the final rounds are done, then asks each probe
/// (<see cref="ProbeAsync"/>).</item>
/// <item>After the last round it waits for the memory to settle once more, stops the server (which writes the call log) and reads the memory, the
/// turns and the call log from its database (<see cref="MemoryScan"/>).</item>
/// </list>
/// </summary>
internal sealed class AdventureRun(HarnessOptions options, string model, AdventureScript script, string dataDirectory, TextWriter log)
{
    /// <summary>The call log's purpose of a probe's call.</summary>
    public const string ProbePurpose = "memory_probe";

    /// <summary>How often the run looks whether what it waits for has happened.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The host retries a failed DM turn this many times before the run gives up.</summary>
    private const int TurnRetries = 2;

    private string UtilityModel => options.UtilityModel ?? model;

    /// <summary>The run's users and adventure.</summary>
    private sealed record Table(ServerApi Host, Dictionary<string, ServerApi> Players, long AdventureId, long ProviderId);

    public async Task<RunReport> RunAsync(string reportFolder, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var rounds = script.Rounds.Take(options.MaxRounds ?? int.MaxValue).ToList();
        var checkpoints = new List<CheckpointReport>();
        long adventureId = 0;
        var played = 0;
        string? error = null;
        var host = new HarnessHost(dataDirectory, options.TurnTimeout);
        await using (host)
        {
            try
            {
                var table = await SetUpAsync(host, ct);
                adventureId = table.AdventureId;
                foreach (var round in rounds)
                {
                    await PlayRoundAsync(host, table, round, ct);
                    played = round.Round;
                    log.WriteLine(Invariant($"  {model} {script.Language}: round {round.Round}/{rounds.Count} done after {clock.Elapsed:hh\\:mm\\:ss}."));
                    if (script.Probes.Where(p => p.After.Contains(round.Round)).ToList() is { Count: > 0 } probes)
                    {
                        checkpoints.Add(await CheckpointAsync(host, table, round.Round, probes, ct));
                    }
                }
                await SettleAsync(host, adventureId, ct);
            }
            catch (Exception ex) when (ex is HarnessException or HttpRequestException or TimeoutException)
            {
                error = ex.Message;
                log.WriteLine($"  {model} {script.Language}: stopped: {error}");
            }
        }
        // The server is stopped: its call log is written, and nothing holds the database any more.
        SqliteConnection.ClearAllPools();
        var scan = adventureId > 0 ? await MemoryScan.ReadAsync(host.DatabasePath, adventureId, ct) : MemoryScan.Empty;
        var answers = checkpoints.SelectMany(c => c.Probes.Where(p => p.Error is null).Select(p => new StoryText(TextKinds.ProbeAnswer, c.Round, false, p.Answer)));
        return new RunReport(model, UtilityModel, script.Language, script.Id, rounds.Count, played, Math.Round(clock.Elapsed.TotalSeconds, 1), error,
            checkpoints.Count == 0 ? null : checkpoints.Average(c => c.Score), checkpoints,
            [.. (script.Secrets ?? []).Select(s => SecretCheck.Check(s, scan.Texts))],
            DriftCheck.Check([.. scan.Texts, .. answers], script.Language), scan.Counts, scan.Usage, scan.AnsweringModels,
            Path.GetRelativePath(reportFolder, dataDirectory).Replace('\\', '/'));
    }

    private async Task<Table> SetUpAsync(HarnessHost host, CancellationToken ct)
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
        var table = new Table(admin, players, adventureId, providerId);
        await WaitAsync(async () =>
        {
            if ((await admin.GetAsync($"/api/adventures/{adventureId}", ct))["state"]?.GetValue<string>() == "setup")
            {
                throw new HarnessException("The start failed (the campaign bible or the opening); the adventure is back in Setup. See the call log in the run's data.");
            }
            return await RoundAsync(table, ct) is { Round: >= 1, Phase: Phases.Players };
        }, options.TurnTimeout, "the campaign bible and the opening", ct);
        return table;
    }

    private static JsonObject Register(string username, string password) =>
        new() { ["username"] = username, ["password"] = password, ["uiLanguage"] = "en" };

    private async Task PlayRoundAsync(HarnessHost host, Table table, ScriptRound round, CancellationToken ct)
    {
        var id = table.AdventureId;
        foreach (var (name, player) in table.Players)
        {
            await RollAsync(player, id, round.Round, ct);
            if (round.Actions.TryGetValue(name, out var text))
            {
                await ActAsync(player, id, round.Round, name, text, ct);
            }
        }
        for (var tries = 0; ; tries++)
        {
            if (await RoundAsync(table, ct) is { Phase: Phases.Players or Phases.Failed } open && open.Round == round.Round)
            {
                // Someone held back (or the turn failed): the host starts the turn.
                await table.Host.PostAsync($"/api/adventures/{id}/turn", new JsonObject { ["round"] = round.Round }, ct);
            }
            var settled = await WaitForAsync(async () => await RoundAsync(table, ct) is var r && Settled(r, round.Round) ? r : null,
                options.TurnTimeout, Invariant($"the DM turn of round {round.Round}"), ct);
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
            var window = (await RoundAsync(table, ct)).EditWindow ?? throw new HarnessException(Invariant($"Round {round.Round}'s DM turn has no edit window."));
            var text = TurnText(host, id, round.Round) + "\n\n" + append;
            await table.Host.PutAsync($"/api/adventures/{id}/turn", new JsonObject { ["round"] = round.Round, ["attempt"] = window.Attempt, ["text"] = text }, ct);
        }
        if (round.EndChapter)
        {
            try
            {
                await table.Host.PostAsync($"/api/adventures/{id}/chapter/end", null, ct);
            }
            catch (HarnessException ex) when (ex.Code == Memory.MemoryErrors.ChapterJustStarted)
            {
                // A chapter closed just before (the Archivist saw a scene end): the open one has no final round to end with yet.
                log.WriteLine(Invariant($"  {model} {script.Language}: the chapter just started; the host does not end it after round {round.Round}."));
            }
        }
    }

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

    private async Task<CheckpointReport> CheckpointAsync(HarnessHost host, Table table, int round, IReadOnlyList<ScriptProbe> probes, CancellationToken ct)
    {
        await SettleAsync(host, table.AdventureId, ct);
        var reports = new List<ProbeReport>();
        foreach (var probe in probes)
        {
            reports.Add(await ProbeAsync(host, table, round, probe, ct));
        }
        var checkpoint = new CheckpointReport(round, reports.Average(r => r.Score), reports);
        log.WriteLine(Invariant($"  {model} {script.Language}: probes after round {round}: {checkpoint.Score * 100:0}%."));
        return checkpoint;
    }

    /// <summary>
    /// Asks one probe after round <paramref name="round"/> (docs/memory-harness.md): the prompt is the DM turn of the next round as the server would
    /// build it now (<see cref="PlayService.TurnInputAsync"/>, with every character holding back), reading the memory a turn reads
    /// (<see cref="TurnRunner.WithMemoryAsync"/>) for what the turn is about plus the question, built within the same budgets
    /// (<see cref="DmPrompts.TryPlan(TurnInput)"/>); the probe's instruction (<see cref="ProbePrompt"/>) follows the turn's own in its last message.
    /// The call goes through the DM's own call path (<see cref="DmWork.GenerateAsync"/>), so the call log records it (<see cref="ProbePurpose"/>).
    /// </summary>
    private async Task<ProbeReport> ProbeAsync(HarnessHost host, Table table, int round, ScriptProbe probe, CancellationToken ct)
    {
        var services = host.Services;
        var adventure = await services.GetRequiredService<AdventureStore>().GetAsync(table.AdventureId, ct)
            ?? throw new HarnessException("The adventure is gone.");
        var next = round + 1;
        var input = await services.GetRequiredService<PlayService>().TurnInputAsync(adventure, next, [], null, ct);
        input = input with { Actions = [.. input.Adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, HoldingBack: true, Text: ""))] };
        input = await services.GetRequiredService<TurnRunner>().WithMemoryAsync(table.AdventureId, input, [probe.Question, .. TurnRunner.Query(input)], ct);
        if (DmPrompts.TryPlan(input) is not { } plan)
        {
            return Failed(probe, TurnErrors.ContextTooSmall, 0);
        }
        var messages = ProbePrompt.With(plan.Messages, script.ProbeInstruction, probe.Question);
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.TurnTimeout);
        var reply = await services.GetRequiredService<DmWork>().GenerateAsync(table.ProviderId, new LlmCallInfo(ProbePurpose, table.AdventureId, next), messages, null,
            timeout.Token);
        var latency = clock.ElapsedMilliseconds;
        if (reply is null)
        {
            ct.ThrowIfCancellationRequested();
            return Failed(probe, "timeout", latency);
        }
        if (reply.Error is { } error)
        {
            return Failed(probe, error, latency);
        }
        var answer = MechanicalTags.Parse(reply.Text).Narration.Trim();
        var score = ProbeScoring.Score(answer, probe.Expect);
        return new ProbeReport(probe.Id, probe.Question, answer, score.Score, [.. score.Matched], [.. score.Missing], null, latency);
    }

    private static ProbeReport Failed(ScriptProbe probe, string error, long latency) =>
        new(probe.Id, probe.Question, "", 0, [], [.. probe.Expect.Select(g => g[0])], error, latency);

    /// <summary>Waits until no turn-final job of the adventure is pending or running: the final rounds are archived and their chapters closed.</summary>
    private async Task SettleAsync(HarnessHost host, long adventureId, CancellationToken ct) =>
        await WaitAsync(async () =>
        {
            await using var connection = await host.Services.GetRequiredService<Db>().OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM turn_final_jobs WHERE adventure_id = $id AND state IN ('pending', 'running')";
            command.Parameters.AddWithValue("$id", adventureId);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0;
        }, options.SettleTimeout, "the Archivist and the chapters", ct);

    /// <summary>The text of the round's DM turn as the event log holds it now: its newest finished attempt.</summary>
    private static string TurnText(HarnessHost host, long adventureId, int round)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = host.DatabasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id
            WHERE r.adventure_id = $id AND r.number = $round AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$id", adventureId);
        command.Parameters.AddWithValue("$round", round);
        return command.ExecuteScalar() as string ?? throw new HarnessException(Invariant($"Round {round} has no DM turn."));
    }

    private sealed record RoundView(int? Round, string Phase, string? Error, EditWindowRef? EditWindow);

    private sealed record EditWindowRef(int Round, int Attempt);

    private static async Task<RoundView> RoundAsync(Table table, CancellationToken ct)
    {
        var view = await table.Host.GetAsync($"/api/adventures/{table.AdventureId}/round", ct);
        var window = view["editWindow"];
        return new RoundView(view["round"]?.GetValue<int>(), view["phase"]?.GetValue<string>() ?? "", view["error"]?.GetValue<string>(),
            window is null ? null : new EditWindowRef(window["round"]!.GetValue<int>(), window["attempt"]!.GetValue<int>()));
    }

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

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The probe's prompt: a DM turn's messages with the script's probe instruction (its question filled in) after the turn's instruction, in the same
/// last user message, so the roles still alternate as every chat template wants.
/// </summary>
public static class ProbePrompt
{
    public static IReadOnlyList<ChatMessage> With(IReadOnlyList<ChatMessage> messages, string instruction, string question)
    {
        var probe = instruction.Replace(AdventureScript.QuestionPlaceholder, question, StringComparison.Ordinal);
        return messages.Count > 0 && messages[^1] is { Role: "user" } last
            ? [.. messages.Take(messages.Count - 1), last with { Content = last.Content + "\n\n" + probe }]
            : [.. messages, new ChatMessage("user", probe)];
    }
}
