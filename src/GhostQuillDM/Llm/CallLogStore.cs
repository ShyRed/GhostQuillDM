using System.Globalization;
using System.Text.Json;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Llm;

/// <summary>
/// Token totals for the usage display (#29): of an adventure (<see cref="CallLogStore.AdventureUsageAsync"/>, never pruned) or of a
/// provider over the call log's retention (<see cref="CallLogStore.ProviderUsageAsync"/>). Completion tokens include reasoning tokens;
/// <see cref="EstimatedCalls"/> counts the calls whose tokens the server did not report.
/// </summary>
public sealed record UsageTotals(long Calls, long PromptTokens, long CompletionTokens, long ReasoningTokens, long EstimatedCalls)
{
    public static readonly UsageTotals None = new(0, 0, 0, 0, 0);

    /// <summary>Prompt and completion tokens together.</summary>
    public long TotalTokens => PromptTokens + CompletionTokens;
}

/// <summary>One call in the inspector's list.</summary>
public sealed record CallSummary(
    long Id,
    DateTimeOffset At,
    string Purpose,
    long ProviderId,
    string ProviderName,
    string RequestedModel,
    string? AnsweringModel,
    bool ModelSubstituted,
    int? Round,
    int? Attempt,
    bool Retry,
    string? JsonMode,
    int? PromptTokens,
    int? CompletionTokens,
    int? ReasoningTokens,
    bool UsageEstimated,
    long LatencyMs,
    long? FirstTokenMs,
    string Outcome);

/// <summary>One call with its prompt and reply, for the inspector's detail view.</summary>
public sealed record CallDetail(
    CallSummary Call,
    long? AdventureId,
    string? AdventureTitle,
    long QueuedMs,
    int? MaxTokens,
    string? FinishReason,
    int? HttpStatus,
    string? Error,
    List<ChatMessage> Messages,
    string Response,
    string? Reasoning);

/// <summary>
/// A page of the call log, newest first: of one adventure (with its title and token totals), or of the calls without one (provider
/// tests). <see cref="Next"/> is the <c>before</c> of the next page, null on the last.
/// </summary>
public sealed record CallLogPage(long? AdventureId, string? AdventureTitle, int RetentionDays, UsageTotals? Usage, List<CallSummary> Calls, long? Next);

/// <summary>
/// One provider's token totals over the call log's retention, under the name the calls were made with. <see cref="NameStatus"/> says
/// what that name is now: <c>current</c> (the provider with this id has it), <c>earlier</c> (the provider with this id has since been
/// renamed, or is a new provider that SQLite gave a deleted one's id), or <c>deleted</c> (no provider has this id).
/// </summary>
public sealed record ProviderUsage(long ProviderId, string ProviderName, string NameStatus, UsageTotals Usage);

/// <summary>
/// The token totals per provider of the calls since <see cref="Since"/>, the start of the call log's retention of
/// <see cref="RetentionDays"/> days (#29). Unlike an adventure's totals they are worked out from the call log, so they cover only what
/// it still keeps: pruned calls and the calls of deleted adventures no longer count.
/// </summary>
public sealed record ProviderUsageReport(int RetentionDays, DateTimeOffset Since, List<ProviderUsage> Providers);

/// <summary>The call log in the database (ADR-0020): written by <see cref="CallLogWriter"/>, read by admins, pruned by <see cref="CallLogPruner"/>.</summary>
public sealed class CallLogStore(Db db)
{
    private const string SummaryColumns =
        """
        c.id, c.at, c.purpose, c.provider_id, c.provider_name, c.requested_model, c.answering_model, c.round, c.attempt, c.retry, c.json_mode,
        c.prompt_tokens, c.completion_tokens, c.reasoning_tokens, c.usage_estimated, c.latency_ms, c.first_token_ms, c.outcome
        """;

    /// <summary>
    /// Stores an entry and adds its tokens to its adventure's totals, in one transaction. An entry of an adventure deleted meanwhile is
    /// dropped: deleting an adventure deletes its log.
    /// </summary>
    public async Task InsertAsync(CallRecord r, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var insert = connection.Command(
            """
            INSERT INTO call_log (at, provider_id, provider_name, adventure_id, purpose, round, attempt, retry, json_mode, requested_model, answering_model,
                messages, max_tokens, response, reasoning, finish_reason, prompt_tokens, completion_tokens, reasoning_tokens, usage_estimated,
                latency_ms, first_token_ms, queued_ms, outcome, http_status, error)
            SELECT $at, $provider, $providerName, $adventure, $purpose, $round, $attempt, $retry, $mode, $requested, $answering,
                $messages, $maxTokens, $response, $reasoning, $finish, $prompt, $completion, $reasoningTokens, $estimated,
                $latency, $firstToken, $queued, $outcome, $status, $error
            WHERE $adventure IS NULL OR EXISTS (SELECT 1 FROM adventures WHERE id = $adventure)
            """, transaction))
        {
            insert.With("$at", Timestamp(r.At))
                .With("$provider", r.ProviderId)
                .With("$providerName", r.ProviderName)
                .With("$adventure", r.Call.AdventureId)
                .With("$purpose", r.Call.Purpose)
                .With("$round", r.Call.Round)
                .With("$attempt", r.Call.Attempt)
                .With("$retry", r.Call.Retry)
                .With("$mode", r.JsonMode)
                .With("$requested", r.RequestedModel)
                .With("$answering", r.AnsweringModel)
                .With("$messages", JsonSerializer.Serialize([.. r.Messages], OpenAiJsonContext.Default.ListChatMessage))
                .With("$maxTokens", r.MaxTokens)
                .With("$response", r.Response)
                .With("$reasoning", r.Reasoning)
                .With("$finish", r.FinishReason)
                .With("$prompt", r.PromptTokens)
                .With("$completion", r.CompletionTokens)
                .With("$reasoningTokens", r.ReasoningTokens)
                .With("$estimated", r.UsageEstimated)
                .With("$latency", r.LatencyMs)
                .With("$firstToken", r.FirstTokenMs)
                .With("$queued", r.QueuedMs)
                .With("$outcome", r.Outcome)
                .With("$status", r.HttpStatus)
                .With("$error", r.Error);
            if (await insert.ExecuteNonQueryAsync(ct) == 0)
            {
                return;
            }
        }
        if (r.Call.AdventureId is { } adventure)
        {
            await using var usage = connection.Command(
                """
                INSERT INTO adventure_usage (adventure_id, calls, prompt_tokens, completion_tokens, reasoning_tokens, estimated_calls)
                VALUES ($adventure, 1, $prompt, $completion, $reasoning, $estimated)
                ON CONFLICT (adventure_id) DO UPDATE SET
                    calls = calls + 1,
                    prompt_tokens = prompt_tokens + excluded.prompt_tokens,
                    completion_tokens = completion_tokens + excluded.completion_tokens,
                    reasoning_tokens = reasoning_tokens + excluded.reasoning_tokens,
                    estimated_calls = estimated_calls + excluded.estimated_calls
                """, transaction)
                .With("$adventure", adventure)
                .With("$prompt", r.PromptTokens ?? 0)
                .With("$completion", r.CompletionTokens ?? 0)
                .With("$reasoning", r.ReasoningTokens ?? 0)
                .With("$estimated", r.UsageEstimated ? 1 : 0);
            await usage.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>An adventure's token totals over all its calls, pruned ones included.</summary>
    public async Task<UsageTotals> AdventureUsageAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await UsageAsync(connection, adventureId, ct);
    }

    /// <summary>The token totals of every adventure that has made a call, by adventure id, for the admin's adventure list.</summary>
    public async Task<Dictionary<long, UsageTotals>> AllAdventureUsageAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "SELECT adventure_id, calls, prompt_tokens, completion_tokens, reasoning_tokens, estimated_calls FROM adventure_usage");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var totals = new Dictionary<long, UsageTotals>();
        while (await reader.ReadAsync(ct))
        {
            totals[reader.GetInt64(0)] = ReadTotals(reader, 1);
        }
        return totals;
    }

    /// <summary>
    /// The per-provider totals' query. It reads only columns of <c>call_log_usage_by_time</c> (migration 12), so it never touches the
    /// stored prompts and replies; a test checks the plan.
    /// </summary>
    internal const string ProviderUsageSql =
        """
        SELECT c.provider_id, c.provider_name,
            CASE WHEN p.id IS NULL THEN 'deleted' WHEN p.name = c.provider_name THEN 'current' ELSE 'earlier' END AS status,
            COUNT(*), COALESCE(SUM(c.prompt_tokens), 0), COALESCE(SUM(c.completion_tokens), 0), COALESCE(SUM(c.reasoning_tokens), 0),
            SUM(c.usage_estimated)
        FROM call_log c LEFT JOIN providers p ON p.id = c.provider_id
        WHERE c.at >= $since
        GROUP BY c.provider_id, c.provider_name
        ORDER BY c.provider_id, status = 'current' DESC, c.provider_name COLLATE NOCASE
        """;

    /// <summary>
    /// The token totals per provider and provider name (as logged) of the calls since <paramref name="since"/>, provider tests included:
    /// by provider id, so a renamed provider's rows sit together, with its current name first.
    /// </summary>
    public async Task<List<ProviderUsage>> ProviderUsageAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(ProviderUsageSql).With("$since", Timestamp(since));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var providers = new List<ProviderUsage>();
        while (await reader.ReadAsync(ct))
        {
            providers.Add(new ProviderUsage(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), ReadTotals(reader, 3)));
        }
        return providers;
    }

    /// <summary>
    /// A page of the calls of <paramref name="adventureId"/> (null: the calls without an adventure), newest first, older than the call
    /// <paramref name="before"/> if given; null when the adventure does not exist.
    /// </summary>
    public async Task<CallLogPage?> PageAsync(long? adventureId, long? before, int limit, int retentionDays, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        string? title = null;
        UsageTotals? usage = null;
        if (adventureId is { } adventure)
        {
            await using var find = connection.Command("SELECT title FROM adventures WHERE id = $id").With("$id", adventure);
            if (await find.ExecuteScalarAsync(ct) is not string found)
            {
                return null;
            }
            title = found;
            usage = await UsageAsync(connection, adventure, ct);
        }
        await using var command = connection.Command(
            $"""
            SELECT {SummaryColumns}
            FROM call_log c
            WHERE c.adventure_id IS $adventure AND ($before IS NULL OR c.id < $before)
            ORDER BY c.id DESC
            LIMIT $limit
            """)
            .With("$adventure", adventureId)
            .With("$before", before)
            .With("$limit", limit + 1);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var calls = new List<CallSummary>();
        while (await reader.ReadAsync(ct))
        {
            calls.Add(ReadSummary(reader));
        }
        long? next = null;
        if (calls.Count > limit)
        {
            calls.RemoveAt(limit);
            next = calls[^1].Id;
        }
        return new CallLogPage(adventureId, title, retentionDays, usage, calls, next);
    }

    /// <summary>One call with its prompt and reply; null if there is none (pruned, or its adventure deleted).</summary>
    public async Task<CallDetail?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT {SummaryColumns},
                c.adventure_id, c.queued_ms, c.max_tokens, c.finish_reason, c.http_status, c.error, c.messages, c.response, c.reasoning, a.title
            FROM call_log c
            LEFT JOIN adventures a ON a.id = c.adventure_id
            WHERE c.id = $id
            """).With("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        const int Detail = 18;
        return new CallDetail(
            ReadSummary(reader),
            AdventureId: reader.IsDBNull(Detail) ? null : reader.GetInt64(Detail),
            AdventureTitle: reader.GetNullableString(Detail + 9),
            QueuedMs: reader.GetInt64(Detail + 1),
            MaxTokens: NullableInt(reader, Detail + 2),
            FinishReason: reader.GetNullableString(Detail + 3),
            HttpStatus: NullableInt(reader, Detail + 4),
            Error: reader.GetNullableString(Detail + 5),
            Messages: JsonSerializer.Deserialize(reader.GetString(Detail + 6), OpenAiJsonContext.Default.ListChatMessage) ?? [],
            Response: reader.GetString(Detail + 7),
            Reasoning: reader.GetNullableString(Detail + 8));
    }

    /// <summary>Deletes the entries from before <paramref name="cutoff"/>; returns how many. Adventure totals stay.</summary>
    public async Task<int> PruneAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM call_log WHERE at < $cutoff").With("$cutoff", Timestamp(cutoff));
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<UsageTotals> UsageAsync(SqliteConnection connection, long adventureId, CancellationToken ct)
    {
        await using var command = connection.Command(
            "SELECT calls, prompt_tokens, completion_tokens, reasoning_tokens, estimated_calls FROM adventure_usage WHERE adventure_id = $id")
            .With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadTotals(reader, 0) : UsageTotals.None;
    }

    /// <summary>Calls, prompt, completion and reasoning tokens and estimated calls, in five columns from <paramref name="first"/> on.</summary>
    private static UsageTotals ReadTotals(SqliteDataReader r, int first) =>
        new(r.GetInt64(first), r.GetInt64(first + 1), r.GetInt64(first + 2), r.GetInt64(first + 3), r.GetInt64(first + 4));

    private static CallSummary ReadSummary(SqliteDataReader r)
    {
        var requested = r.GetString(5);
        var answering = r.GetNullableString(6);
        return new CallSummary(
            Id: r.GetInt64(0),
            At: DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Purpose: r.GetString(2),
            ProviderId: r.GetInt64(3),
            ProviderName: r.GetString(4),
            RequestedModel: requested,
            AnsweringModel: answering,
            ModelSubstituted: answering is not null && !LlmModels.Same(requested, answering),
            Round: NullableInt(r, 7),
            Attempt: NullableInt(r, 8),
            Retry: r.GetBoolean(9),
            JsonMode: r.GetNullableString(10),
            PromptTokens: NullableInt(r, 11),
            CompletionTokens: NullableInt(r, 12),
            ReasoningTokens: NullableInt(r, 13),
            UsageEstimated: r.GetBoolean(14),
            LatencyMs: r.GetInt64(15),
            FirstTokenMs: r.IsDBNull(16) ? null : r.GetInt64(16),
            Outcome: r.GetString(17));
    }

    private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static string Timestamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
