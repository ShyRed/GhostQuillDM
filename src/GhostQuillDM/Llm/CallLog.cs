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

    /// <summary>
    /// The server refused the parameter the call's token cap was sent in (<see cref="TokenCap"/>, #82), so the call was repeated with the other one:
    /// not a failed call. The entry's error names the parameter.
    /// </summary>
    public const string TokenCapUnsupported = "token_cap_unsupported";

    /// <summary>
    /// The server refused the JSON chat's schema, which had number bounds (<c>minimum</c>, <c>maximum</c>, <c>maxItems</c>; #86), so the call was
    /// repeated without them in the same mode: not a failed call. The entry's error holds the server's words.
    /// </summary>
    public const string SchemaBoundsUnsupported = "schema_bounds_unsupported";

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
    string ProviderName,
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

    /// <summary>An embeddings reply (#24): no text, the model that answered and what the server reported of its usage (LM Studio: always 0).</summary>
    public void Complete(LlmEmbeddings embeddings)
    {
        FirstToken();
        _model = embeddings.Model;
        _usage = embeddings.Usage;
    }

    public void End(string outcome, string? error = null)
    {
        _outcome = outcome;
        _error = error is { Length: > MaxErrorChars } ? error[..MaxErrorChars] : error;
    }

    /// <summary>The failure the call ended with, if it did; null while it runs, when it worked and when it was cancelled.</summary>
    public Exception? Failure { get; private set; }

    public void Fail(LlmException failure, string? outcome = null)
    {
        _status = failure.Status;
        Fail(outcome ?? failure.Code, failure);
    }

    /// <summary>The provider could not be reached, or dropped the connection before it answered.</summary>
    public void Fail(HttpRequestException failure) => Fail(LlmErrors.ConnectionFailed, failure);

    /// <summary>The error's text starts with the failure's kind: an exception's own words often say no more than that the request failed.</summary>
    private void Fail(string outcome, Exception failure)
    {
        Failure = failure;
        End(outcome, LlmFailures.KindOf(failure) is { } kind ? $"{kind}: {failure.Message}" : failure.Message);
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
        return new CallRecord(_at, _target.ProviderId, _target.ProviderName, _call, _jsonMode, _target.Endpoint.Model, _model, _messages, _maxTokens, text,
            reasoning, _finishReason, prompt, completion, reasoningTokens, estimated, latency,
            _firstToken is { } first ? (long)_clock.GetElapsedTime(_started, first).TotalMilliseconds : null,
            (long)_queued.TotalMilliseconds, _outcome, _status, _error);
    }

    private static int Estimate(int chars) => (int)Math.Ceiling(chars / CharsPerToken);
}

/// <summary>
/// The call log's inbox: every LLM call adds its entry here when it ends, and <see cref="CallLogWriter"/> writes it in the background, so
/// a slow write never holds up a call (a DM turn keeps streaming) and a failed one never fails it. Bounded by the text it holds
/// (<c>GhostQuill:CallLogQueueBytes</c>, default 64 MB, a DM prompt can be a whole context): while the database is that far behind,
/// further entries are dropped, counted, and reported: the first drop at once, later ones once a minute by a timer, so no drop goes
/// unreported and the log is not flooded.
/// </summary>
public sealed class CallLog(ILogger<CallLog> logger, IOptions<GhostQuillOptions> options, TimeProvider clock) : IDisposable
{
    /// <summary>What an entry costs besides its text (the record, its strings' headers, the numbers).</summary>
    private const long EntryOverhead = 512;

    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly Channel<(CallRecord Record, long Bytes)> _channel =
        Channel.CreateUnbounded<(CallRecord, long)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Lock _warningLock = new();
    private long _queuedBytes;
    private long _dropped;
    private ITimer? _reporter;

    public void Add(CallRecord record)
    {
        var bytes = SizeOf(record);
        if (Interlocked.Add(ref _queuedBytes, bytes) > options.Value.CallLogQueueBytes || !_channel.Writer.TryWrite((record, bytes)))
        {
            Interlocked.Add(ref _queuedBytes, -bytes);
            Drop();
        }
    }

    internal ChannelReader<(CallRecord Record, long Bytes)> Reader => _channel.Reader;

    /// <summary>The bytes of the entries not yet written (or given up), the one being written included; 0 once the writer is idle.</summary>
    internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    /// <summary>An entry has left the inbox (written or not): its bytes no longer count.</summary>
    internal void Done(long bytes) => Interlocked.Add(ref _queuedBytes, -bytes);

    /// <summary>The bytes an entry holds while it waits, about two per character of its text.</summary>
    private static long SizeOf(CallRecord r) =>
        EntryOverhead + 2L * (r.Messages.Sum(m => (long)m.Content.Length) + r.Response.Length + (r.Reasoning?.Length ?? 0) + (r.Error?.Length ?? 0));

    /// <summary>Counts a dropped entry; the first drop is reported at once and starts the timer that reports later ones each minute.</summary>
    private void Drop()
    {
        Interlocked.Increment(ref _dropped);
        lock (_warningLock)
        {
            if (_reporter is not null)
            {
                return;
            }
            _reporter = clock.CreateTimer(_ => Report(), null, WarningInterval, WarningInterval);
        }
        Report();
    }

    /// <summary>Reports the drops counted since the last report, if any.</summary>
    internal void Report()
    {
        if (Interlocked.Exchange(ref _dropped, 0) is var count and > 0)
        {
            logger.LogWarning("The call log is too far behind: {Count} entries were dropped.", count);
        }
    }

    public void Dispose()
    {
        lock (_warningLock)
        {
            _reporter?.Dispose();
        }
        Report();
    }
}

/// <summary>
/// Writes the call log's entries to the database as they come, one at a time, and calibrates the provider's model from each entry's usage
/// (<see cref="TokenCalibrationStore.ObserveAsync"/>, ADR-0025). A failed write is logged (its exception type only, never the entry's text) and
/// the entry dropped; the writer keeps going whatever fails.
/// </summary>
public sealed class CallLogWriter(CallLog log, CallLogStore store, TokenCalibrationStore calibration, ILogger<CallLogWriter> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (record, bytes) in log.Reader.ReadAllAsync(stoppingToken))
            {
                await WriteAsync(record, bytes);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: write what has arrived so far, below.
        }
        while (log.Reader.TryRead(out var rest))
        {
            await WriteAsync(rest.Record, rest.Bytes);
        }
    }

    private async Task WriteAsync(CallRecord record, long bytes)
    {
        try
        {
            try
            {
                await store.InsertAsync(record);
            }
            // Any failure, not only SQLite's: an exception leaving a BackgroundService stops the whole server, and losing one log entry
            // must never do that. Only the type is logged: the entry holds provider and player text, which stays out of the application log.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("An entry of the call log could not be written ({Error}).", Describe(ex));
            }
            try
            {
                await calibration.ObserveAsync(record);
            }
            // As above: a calibration that cannot be stored leaves the estimate as it was.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("A call's token usage could not calibrate its model ({Error}).", Describe(ex));
            }
        }
        finally
        {
            log.Done(bytes);
        }
    }

    private static string Describe(Exception ex) => ex is SqliteException sqlite ? $"SQLite error {sqlite.SqliteErrorCode}" : ex.GetType().Name;
}

/// <summary>
/// Deletes call log entries older than the admin's retention (default 30 days): right after startup (in the background, so a large
/// delete does not hold up the start), then every <c>GhostQuill:CallLogPruneInterval</c>, and soon after an admin changes the retention.
/// </summary>
public sealed class CallLogPruner(CallLogStore store, SettingsStore settings, TimeProvider clock, IOptions<GhostQuillOptions> options,
    ILogger<CallLogPruner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave the host's start before the first delete: SQLite's async calls complete synchronously.
        await Task.Yield();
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

    /// <summary>Prunes in the background now (an admin changed the retention), without holding up the request.</summary>
    public void PruneSoon() => _ = Task.Run(() => PruneAsync(CancellationToken.None));

    /// <summary>Deletes the entries older than the retention now; returns how many. Never throws but for cancellation.</summary>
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
        // Any failure: the pruner must outlive it (an exception leaving a BackgroundService stops the server), and tries again next time.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Pruning the call log failed ({Error}).", ex is SqliteException sqlite ? $"SQLite error {sqlite.SqliteErrorCode}" : ex.GetType().Name);
            return 0;
        }
    }
}
