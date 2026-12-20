using System.Text;
using System.Threading.Channels;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Llm;

/// <summary>How an LLM call ended, besides the error codes of <see cref="LlmErrors"/> it can end with.</summary>
public static class CallOutcomes
{
    public const string Ok = "ok";

    /// <summary>The call was cancelled (the adventure was finished or deleted, the server stopped, or the caller stopped listening).</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The server rejected the JSON chat's <c>response_format</c> (HTTP 400), so the chat stepped down a mode: not a failed call.</summary>
    public const string JsonModeUnsupported = "json_mode_unsupported";

    /// <summary>The call ended in a way the server did not foresee.</summary>
    public const string ServerError = "server_error";
}

/// <summary>
/// One entry of the call log (ADR-0020): which call it was, the full request messages and the reply (with a reasoning model's thinking),
/// how it ended, its token usage (estimated, and marked so, when the server sent none) and its timing.
/// </summary>
public sealed record CallRecord(
    DateTimeOffset At,
    long ProviderId,
    LlmCallInfo Call,
    string? JsonMode,
    string RequestedModel,
    string? AnsweringModel,
    IReadOnlyList<ChatMessage> Messages,
    int? MaxTokens,
    string Response,
    string? Reasoning,
    string? FinishReason,
    int? PromptTokens,
    int? CompletionTokens,
    int? ReasoningTokens,
    bool UsageEstimated,
    long LatencyMs,
    long? FirstTokenMs,
    long QueuedMs,
    string Outcome,
    int? HttpStatus,
    string? Error);

/// <summary>Collects what one LLM call sends and gets, for its call log entry. Not thread-safe: one call, one recorder.</summary>
internal sealed class CallRecorder
{
    /// <summary>Characters per token for the estimate when the server reports no usage (between English prose's ~3.8 and German's ~3.1).</summary>
    private const double CharsPerToken = 3.0;

    private const int MaxErrorChars = 2000;

    private readonly TimeProvider _clock;
    private readonly LlmTarget _target;
    private readonly LlmCallInfo _call;
    private readonly IReadOnlyList<ChatMessage> _messages;
    private readonly int? _maxTokens;
    private readonly string? _jsonMode;
    private readonly TimeSpan _queued;
    private readonly DateTimeOffset _at;
    private readonly long _started;
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _reasoning = new();
    private long? _firstToken;
    private string? _model;
    private string? _finishReason;
    private TokenUsage? _usage;
    private string _outcome = CallOutcomes.Cancelled;
    private int? _status;
    private string? _error;

    public CallRecorder(TimeProvider clock, LlmTarget target, LlmCallInfo call, IReadOnlyList<ChatMessage> messages, int? maxTokens,
        string? jsonMode, TimeSpan queued)
    {
        _clock = clock;
        _target = target;
        _call = call;
        _messages = messages;
        _maxTokens = maxTokens;
        _jsonMode = jsonMode;
        _queued = queued;
        _at = clock.GetUtcNow();
        _started = clock.GetTimestamp();
    }

    public void Observe(LlmStreamEvent item)
    {
        switch (item)
        {
            case LlmTextDelta delta:
                FirstToken();
                _text.Append(delta.Text);
                break;
            case LlmReasoningDelta thinking:
                FirstToken();
                _reasoning.Append(thinking.Text);
                break;
            case LlmModel model:
                _model = model.Model;
                break;
            case LlmFinish finish:
                _finishReason = finish.Reason;
                break;
            case LlmUsage used:
                _usage = used.Usage;
                break;
        }
    }

    /// <summary>A non-streamed reply: its first token is the whole of it.</summary>
    public void Complete(LlmCompletion completion)
    {
        FirstToken();
        _text.Append(completion.Content);
        _reasoning.Append(completion.Reasoning);
        _model = completion.Model;
        _finishReason = completion.FinishReason;
        _usage = completion.Usage;
    }

    public void End(string outcome, string? error = null)
    {
        _outcome = outcome;
        _error = error is { Length: > MaxErrorChars } ? error[..MaxErrorChars] : error;
    }

    public void Fail(LlmException failure, string? outcome = null)
    {
        _status = failure.Status;
        End(outcome ?? failure.Code, failure.Message);
    }

    private void FirstToken() => _firstToken ??= _clock.GetTimestamp();

    public CallRecord Finish()
    {
        var latency = (long)_clock.GetElapsedTime(_started).TotalMilliseconds;
        var text = _text.ToString();
        var reasoning = _reasoning.Length > 0 ? _reasoning.ToString() : null;
        int? prompt = _usage?.PromptTokens;
        int? completion = _usage?.CompletionTokens;
        var reasoningTokens = _usage?.CompletionTokensDetails?.ReasoningTokens;
        var estimated = false;
        // A call that never reached the model (refused, rejected before any work) used no tokens; one that did but reported none is estimated.
        if (_usage is null && (text.Length > 0 || reasoning is not null || _outcome == CallOutcomes.Ok))
        {
            estimated = true;
            prompt = Estimate(_messages.Sum(m => m.Content.Length));
            completion = Estimate(text.Length + (reasoning?.Length ?? 0));
            reasoningTokens = reasoning is null ? null : Estimate(reasoning.Length);
        }
        return new CallRecord(_at, _target.ProviderId, _call, _jsonMode, _target.Endpoint.Model, _model, _messages, _maxTokens, text,
            reasoning, _finishReason, prompt, completion, reasoningTokens, estimated, latency,
            _firstToken is { } first ? (long)_clock.GetElapsedTime(_started, first).TotalMilliseconds : null,
            (long)_queued.TotalMilliseconds, _outcome, _status, _error);
    }

    private static int Estimate(int chars) => (int)Math.Ceiling(chars / CharsPerToken);
}

/// <summary>
/// The call log's inbox: every LLM call adds its entry here when it ends, and <see cref="CallLogWriter"/> writes it in the background, so
/// a slow write never holds up a call (a DM turn keeps streaming) and a failed one never fails it. Bounded: if the database falls far
/// behind, further entries are dropped and that is logged.
/// </summary>
public sealed class CallLog(ILogger<CallLog> logger)
{
    private const int Capacity = 10_000;

    private readonly Channel<CallRecord> _channel = Channel.CreateBounded<CallRecord>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true },
        _ => logger.LogWarning("The call log is too far behind; an entry was dropped."));

    public void Add(CallRecord record) => _ = _channel.Writer.TryWrite(record);

    internal ChannelReader<CallRecord> Reader => _channel.Reader;
}

/// <summary>Writes the call log's entries to the database as they come, one at a time; a failed write is logged and the entry dropped.</summary>
public sealed class CallLogWriter(CallLog log, CallLogStore store, ILogger<CallLogWriter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var record in log.Reader.ReadAllAsync(stoppingToken))
            {
                await WriteAsync(record);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: write what has arrived so far, below.
        }
        while (log.Reader.TryRead(out var record))
        {
            await WriteAsync(record);
        }
    }

    private async Task WriteAsync(CallRecord record)
    {
        try
        {
            await store.InsertAsync(record);
        }
        catch (SqliteException ex)
        {
            // Only the code: the entry holds provider and player text, which stays out of the application log.
            logger.LogWarning("An entry of the call log could not be written (SQLite error {Code}).", ex.SqliteErrorCode);
        }
    }
}

/// <summary>Deletes call log entries older than the admin's retention (default 30 days): at startup, then every <c>GhostQuill:CallLogPruneInterval</c>.</summary>
public sealed class CallLogPruner(CallLogStore store, SettingsStore settings, TimeProvider clock, IOptions<GhostQuillOptions> options,
    ILogger<CallLogPruner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(options.Value.CallLogPruneInterval, clock);
            do
            {
                await PruneAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server is stopping.
        }
    }

    /// <summary>Deletes the entries older than the retention now (also when an admin changes it); returns how many.</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        try
        {
            var days = await settings.GetCallLogRetentionDaysAsync(ct);
            var deleted = await store.PruneAsync(clock.GetUtcNow() - TimeSpan.FromDays(days), ct);
            if (deleted > 0)
            {
                logger.LogInformation("{Count} call log entries older than {Days} days were deleted.", deleted, days);
            }
            return deleted;
        }
        catch (SqliteException ex)
        {
            logger.LogWarning("Pruning the call log failed (SQLite error {Code}).", ex.SqliteErrorCode);
            return 0;
        }
    }
}
