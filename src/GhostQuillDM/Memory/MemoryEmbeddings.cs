using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Channels;
using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Memory;

/// <summary>
/// What goes to the embeddings endpoint (#24, ADR-0029): a memory's text or a retrieval's query, normalized as story names are (composed, no format
/// characters), cut to <see cref="MaxTokens"/> by the calibrated characters per token of the provider's utility model in the adventure language
/// (the embedding model's own usage is not reported, LM Studio sends 0), with the scheme's prefix before it. Servers cut longer input at its end
/// without a word (LM Studio at the loaded context, 2,048 tokens for nomic-embed-text); this cut keeps that from happening, and keeps the same
/// text making the same vector.
/// </summary>
public static class EmbeddingTexts
{
    /// <summary>The most tokens of text embedded, well under the 2,048 an embedding model is commonly loaded with.</summary>
    public const int MaxTokens = 1500;

    public static string Document(string scheme, string text, double charsPerToken) => EmbeddingPrefixes.Document(scheme) + Bound(text, charsPerToken);

    public static string Query(string scheme, string text, double charsPerToken) => EmbeddingPrefixes.Query(scheme) + Bound(text, charsPerToken);

    /// <summary>The text normalized and cut to <see cref="MaxTokens"/> by <paramref name="charsPerToken"/>, at a code point.</summary>
    public static string Bound(string text, double charsPerToken)
    {
        var normalized = StoryNames.Normalize(text);
        var limit = (int)(MaxTokens * charsPerToken);
        return TokenEstimates.CodePoints(normalized) <= limit ? normalized : string.Concat(normalized.EnumerateRunes().Take(limit).Select(r => r.ToString()));
    }
}

/// <summary>A batch of memories without a vector of their adventure's current embedding model: their adventure, its provider and language.</summary>
public sealed record EmbeddingBatch(long AdventureId, long ProviderId, string Language, IReadOnlyList<(long Id, string Text)> Memories);

/// <summary>
/// The memories' vectors in the database (<c>memory_vectors</c>, migration 0021, ADR-0029): float32 BLOBs, each with the provider, model, dimension
/// and prefix scheme it was made with (<see cref="VectorKey"/>). Only vectors of one key are ever compared, and only vectors of the provider's
/// current key are stored. A memory whose own embedding failed is recorded in <c>memory_vector_failures</c> and skipped until it is due again.
/// </summary>
public sealed class MemoryVectorStore(Db db)
{
    /// <summary>
    /// The condition, on a provider <c>p</c>, that its current embedding model, dimension and scheme are those of the parameters <c>$model</c>,
    /// <c>$dimension</c> and <c>$prefix</c> of provider <c>$provider</c>.
    /// </summary>
    private const string CurrentKey =
        "p.id = $provider AND p.embedding_model = $model AND p.embedding_dimension = $dimension AND p.embedding_prefix = $prefix";

    /// <summary>The condition, on a row <c>x</c> of a provider <c>p</c> (a vector or a failure), that it has the provider's current key.</summary>
    private const string OfCurrentKey =
        "x.provider_id = p.id AND x.model = p.embedding_model AND x.dimension = p.embedding_dimension AND x.prefix = p.embedding_prefix";

    /// <summary>The most a memory's next try is put off, in multiples of the retry delay (2^10: some 3.5 days at five minutes).</summary>
    private const int MaxBackoffDoublings = 10;

    /// <summary>
    /// The newest memories (at most <paramref name="limit"/>) that lack a vector of their adventure's provider's current embedding model, dimension
    /// and scheme, all of one adventure: that of the newest such memory, so what was just archived goes first and a backfill of older memories
    /// follows. Left out: finished adventures (no DM turn reads their memory), the providers in <paramref name="excluded"/> (busy, or resting
    /// after a call), and memories whose own embedding failed and is not due again before <paramref name="now"/>. Null when there is nothing to
    /// embed.
    /// </summary>
    public async Task<EmbeddingBatch?> NextBatchAsync(IReadOnlyCollection<long> excluded, int limit, DateTimeOffset now, CancellationToken ct = default)
    {
        const string Missing = $"""
            FROM memories m JOIN adventures a ON a.id = m.adventure_id JOIN providers p ON p.id = a.provider_id
            WHERE a.state <> 'finished' AND p.embedding_model IS NOT NULL AND p.embedding_dimension IS NOT NULL
                AND p.id NOT IN (SELECT value FROM json_each($excluded))
                AND NOT EXISTS (SELECT 1 FROM memory_vectors x WHERE x.memory_id = m.id AND {OfCurrentKey})
                AND NOT EXISTS (SELECT 1 FROM memory_vector_failures x WHERE x.memory_id = m.id AND {OfCurrentKey} AND x.version = p.embedding_version
                    AND x.next_try_at > $now)
            """;
        var list = "[" + string.Join(",", excluded.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";
        var at = Timestamp(now);
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        long adventureId;
        long providerId;
        string language;
        await using (var newest = connection.Command($"SELECT m.adventure_id, p.id, a.language {Missing} ORDER BY m.id DESC LIMIT 1", transaction)
            .With("$excluded", list).With("$now", at))
        await using (var reader = await newest.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            (adventureId, providerId, language) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2));
        }
        var memories = new List<(long, string)>();
        await using (var batch = connection.Command($"SELECT m.id, m.text {Missing} AND m.adventure_id = $adventure ORDER BY m.id DESC LIMIT $limit", transaction)
            .With("$excluded", list).With("$now", at).With("$adventure", adventureId).With("$limit", limit))
        await using (var reader = await batch.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                memories.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }
        return new EmbeddingBatch(adventureId, providerId, language, memories);
    }

    /// <summary>
    /// Stores the vectors of the adventure's memories, made with <paramref name="key"/>, in place of any vector or recorded failure they had; a
    /// memory dropped meanwhile (a rebuild) gets none, and none is stored when <paramref name="key"/> is no longer the provider's (it was saved
    /// with another model, dimension or scheme, or deleted, while the call was out), so no vector of an old key outlives the save that deleted
    /// them. Returns how many were stored.
    /// </summary>
    public async Task<int> SaveAsync(long adventureId, VectorKey key, IEnumerable<(long MemoryId, float[] Vector)> vectors, CancellationToken ct = default)
    {
        var stored = 0;
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var (memoryId, vector) in vectors)
        {
            await using (var save = WithKey(connection.Command(
                $"""
                INSERT OR REPLACE INTO memory_vectors (memory_id, adventure_id, provider_id, model, dimension, prefix, vector)
                SELECT $memory, $adventure, $provider, $model, $dimension, $prefix, $vector
                WHERE EXISTS (SELECT 1 FROM memories WHERE id = $memory AND adventure_id = $adventure)
                    AND EXISTS (SELECT 1 FROM providers p WHERE {CurrentKey})
                """, transaction), key)
                .With("$memory", memoryId).With("$adventure", adventureId).With("$vector", Vectors.ToBlob(vector)))
            {
                stored += await save.ExecuteNonQueryAsync(ct);
            }
            await using var done = connection.Command("DELETE FROM memory_vector_failures WHERE memory_id = $memory", transaction).With("$memory", memoryId);
            await done.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return stored;
    }

    /// <summary>
    /// Records that a memory's own embedding with <paramref name="key"/>, by the provider as of its embeddings version <paramref name="version"/>,
    /// failed with <paramref name="error"/>: it is skipped until <paramref name="retryDelay"/> from <paramref name="now"/>, twice as long after each
    /// failure in a row of that version (at most 2^10 times as long). Nothing is recorded when the provider was saved since (its version moved on:
    /// the admin may have fixed the cause), its key is another or the memory is gone; a save of the provider makes every recorded failure moot.
    /// </summary>
    public async Task FailedAsync(long memoryId, VectorKey key, long version, string error, DateTimeOffset now, TimeSpan retryDelay,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var attempts = 1;
        await using (var find = connection.Command(
            "SELECT attempts FROM memory_vector_failures WHERE memory_id = $memory AND provider_id = $provider AND model = $model AND dimension = $dimension "
            + "AND prefix = $prefix AND version = $version", transaction))
        {
            WithKey(find, key).With("$memory", memoryId).With("$version", version);
            if (await find.ExecuteScalarAsync(ct) is long before)
            {
                attempts = (int)Math.Min(before + 1, int.MaxValue);
            }
        }
        var wait = retryDelay * Math.Pow(2, Math.Min(attempts - 1, MaxBackoffDoublings));
        await using (var record = WithKey(connection.Command(
            $"""
            INSERT OR REPLACE INTO memory_vector_failures (memory_id, provider_id, model, dimension, prefix, version, attempts, error, next_try_at)
            SELECT $memory, $provider, $model, $dimension, $prefix, $version, $attempts, $error, $next
            WHERE EXISTS (SELECT 1 FROM memories WHERE id = $memory)
                AND EXISTS (SELECT 1 FROM providers p WHERE {CurrentKey} AND p.embedding_version = $version)
            """, transaction), key)
            .With("$memory", memoryId).With("$version", version).With("$attempts", attempts).With("$error", error).With("$next", Timestamp(now + wait)))
        {
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>Whether any of the adventure's memories has a vector of <paramref name="key"/>.</summary>
    public async Task<bool> AnyAsync(long adventureId, VectorKey key, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = KeyCommand(connection, "SELECT EXISTS (SELECT 1 FROM memory_vectors WHERE {0})", adventureId, key);
        return await find.ExecuteScalarAsync(ct) is long found && found == 1;
    }

    /// <summary>
    /// The cosine similarity of <paramref name="query"/> (normalized, of the key's dimension) with each of the adventure's memory vectors of
    /// <paramref name="key"/>, by memory id: brute force over the BLOBs (ADR-0011), as their dot products, the vectors being normalized.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, double>> SimilaritiesAsync(long adventureId, VectorKey key, float[] query, CancellationToken ct = default)
    {
        var similarities = new Dictionary<long, double>();
        var blob = new byte[4 * key.Dimension];
        var vector = new float[key.Dimension];
        await using var connection = await db.OpenAsync(ct);
        await using var find = KeyCommand(connection, "SELECT memory_id, vector FROM memory_vectors WHERE {0}", adventureId, key);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetBytes(1, 0, blob, 0, blob.Length) != blob.Length)
            {
                continue;
            }
            Vectors.FromBlob(blob, vector);
            similarities[reader.GetInt64(0)] = Vectors.Dot(query, vector);
        }
        return similarities;
    }

    /// <summary>A query of the adventure's vectors of one key; <paramref name="sql"/> is a constant with <c>{0}</c> where the condition goes.</summary>
    private static SqliteCommand KeyCommand(SqliteConnection connection, string sql, long adventureId, VectorKey key) => WithKey(connection.Command(
        string.Format(CultureInfo.InvariantCulture, sql,
            "adventure_id = $adventure AND provider_id = $provider AND model = $model AND dimension = $dimension AND prefix = $prefix")), key)
        .With("$adventure", adventureId);

    /// <summary>Binds a key's parameters: <c>$provider</c>, <c>$model</c>, <c>$dimension</c>, <c>$prefix</c>.</summary>
    private static SqliteCommand WithKey(SqliteCommand command, VectorKey key) =>
        command.With("$provider", key.ProviderId).With("$model", key.Model).With("$dimension", key.Dimension).With("$prefix", key.Prefix);

    private static string Timestamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}

/// <summary>
/// The newest failure of a provider's background embedding (#24), for the providers page: its code, when, and the provider's embeddings version
/// the failing call was made with (the page shows it only while the provider has not been saved since).
/// </summary>
public sealed record EmbeddingFailure(string Code, DateTimeOffset At, long Version);

/// <summary>
/// Embeds memories in the background (#24, ADR-0029): told when a round has been archived or a provider saved (<see cref="Kick"/>), and every
/// <c>GhostQuill:EmbeddingSweepInterval</c>, it embeds the memories that lack a vector of their adventure's provider's current embedding model and
/// scheme, newest first, <see cref="BatchSize"/> to a call. Each call is a background LLM job in the provider's embeddings lane, purpose
/// <c>embedding</c>, in the call log.
/// <list type="bullet">
/// <item>Providers are worked on side by side, one batch of a provider at a time, and a provider rests <c>GhostQuill:EmbeddingBatchInterval</c>
/// after each: new memories go at once, a backfill at that bounded rate, and a provider whose endpoint hangs holds up no other.</item>
/// <item>A failure about the whole endpoint (<see cref="EmbeddingErrors.IsProviderWide"/>: unreachable, too slow, the key or model refused, the
/// wrong dimension or model) stores nothing, and the provider is left alone for <c>GhostQuill:EmbeddingRetryDelay</c>, until it is saved; a
/// failure of a call made before the provider was last saved backs nothing off.</item>
/// <item>Any other failure may be one input's (a server refusing a text too long for it): the batch is split in halves until the inputs that fail
/// alone are found; those are recorded (<see cref="MemoryVectorStore.FailedAsync"/>) and skipped until they are due again, and the rest get their
/// vectors. Only a batch of several inputs none of which worked backs its provider off too.</item>
/// </list>
/// Only codes are logged, never text. Nothing it does reaches play.
/// </summary>
public sealed class MemoryEmbedder(MemoryVectorStore vectors, ProviderStore providers, TokenCalibrationStore calibration, LlmGateway llm,
    TimeProvider clock, IOptions<GhostQuillOptions> options, ILogger<MemoryEmbedder> logger) : BackgroundService
{
    /// <summary>The memories embedded in one call (a batch of 16 took 56 ms on LM Studio, research §3).</summary>
    public const int BatchSize = 16;

    private readonly Channel<bool> _kicks = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>The providers whose batch is under way, with its task (which a stop waits for).</summary>
    private readonly ConcurrentDictionary<long, Task> _busy = new();

    /// <summary>Until when a provider rests: the batch interval after a call, or the retry delay after a failure about its whole endpoint.</summary>
    private readonly ConcurrentDictionary<long, DateTimeOffset> _restUntil = new();

    /// <summary>The newest failure of each provider since its last success or save.</summary>
    private readonly ConcurrentDictionary<long, EmbeddingFailure> _failures = new();

    /// <summary>
    /// There may be memories to embed: a round was archived, or a provider was saved (<paramref name="providerId"/>, after its save committed: its
    /// settings may now work, so its back-off and its failure end; calls made before carry its older embeddings version, and back nothing off).
    /// </summary>
    public void Kick(long? providerId = null)
    {
        if (providerId is { } id)
        {
            _restUntil.TryRemove(id, out _);
            _failures.TryRemove(id, out _);
        }
        _kicks.Writer.TryWrite(true);
    }

    /// <summary>The newest failure of the provider's background embedding since its last success or save, or null.</summary>
    public EmbeddingFailure? FailureOf(long providerId) => _failures.GetValueOrDefault(providerId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave the host's start: SQLite's async calls complete synchronously.
        await Task.Yield();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await StartBatchesAsync(stoppingToken);
                await WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server is stopping; batches under way see the same token.
        }
    }

    /// <summary>
    /// Stops: the loop ends, and the batches under way, which see the same stopping token (their calls are cancelled, their stores do not start),
    /// are waited for within the host's shutdown timeout, so none writes after the host is gone.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await Task.WhenAll(_busy.Values).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The shutdown timeout passed first: the host stops anyway.
        }
    }

    /// <summary>Waits for a kick, the sweep interval, or the end of the soonest rest, whichever comes first.</summary>
    private async Task WaitAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var wait = _restUntil.Values.Where(until => until > now).Select(until => until - now).Append(options.Value.EmbeddingSweepInterval).Min();
        using var sweep = new CancellationTokenSource(wait, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sweep.Token);
        try
        {
            await _kicks.Reader.ReadAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Time to look again.
        }
    }

    /// <summary>Starts a batch for every provider that has memories to embed and is neither busy nor resting. Never throws but for cancellation.</summary>
    private async Task StartBatchesAsync(CancellationToken ct)
    {
        while (true)
        {
            EmbeddingBatch? batch;
            try
            {
                var now = clock.GetUtcNow();
                var excluded = _busy.Keys.Concat(_restUntil.Where(r => r.Value > now).Select(r => r.Key)).Distinct().ToList();
                batch = await vectors.NextBatchAsync(excluded, BatchSize, now, ct);
            }
            // Any failure (a busy database past its timeout): the embedder must outlive it, and looks again at the next sweep.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Finding memories to embed failed ({Error}); it is tried again later.", Describe(ex));
                return;
            }
            if (batch is null)
            {
                return;
            }
            // Marked busy before it starts, so the next look never starts a second batch of the provider; it frees itself when done.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _busy[batch.ProviderId] = started.Task;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync(batch, ct);
                }
                finally
                {
                    started.TrySetResult();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>One provider's batch, then its rest; whatever happens, the provider is free again and the loop is told.</summary>
    private async Task RunAsync(EmbeddingBatch batch, CancellationToken ct)
    {
        try
        {
            await EmbedBatchAsync(batch, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server is stopping.
        }
        // Any other failure (a busy database past its timeout): the embedder must outlive it, and the provider rests as after a failure.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Embedding memories of adventure {Adventure} failed ({Error}); it is tried again later.", batch.AdventureId, Describe(ex));
            Rest(batch.ProviderId, options.Value.EmbeddingRetryDelay);
        }
        finally
        {
            Rest(batch.ProviderId, options.Value.EmbeddingBatchInterval);
            _busy.TryRemove(batch.ProviderId, out _);
            _kicks.Writer.TryWrite(true);
        }
    }

    /// <summary>Lets the provider rest at least <paramref name="span"/> from now (a longer rest already set stays).</summary>
    private void Rest(long providerId, TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return;
        }
        var until = clock.GetUtcNow() + span;
        _restUntil.AddOrUpdate(providerId, until, (_, before) => before > until ? before : until);
    }

    /// <summary>Embeds a batch (<see cref="MemoryEmbedder"/>): the call, the split of a failing one, the back-off.</summary>
    internal async Task EmbedBatchAsync(EmbeddingBatch batch, CancellationToken ct = default)
    {
        EmbeddingTarget? target;
        try
        {
            target = await providers.GetEmbeddingTargetAsync(batch.ProviderId, ct);
        }
        catch (CryptographicException)
        {
            if (await providers.GetEmbeddingVersionAsync(batch.ProviderId, ct) is { } version)
            {
                await BackOffAsync(batch, version, EmbeddingErrors.ApiKeyUnreadable, ct);
            }
            return;
        }
        if (target is null || await providers.GetAsync(batch.ProviderId, ct) is not { } provider)
        {
            // Its endpoint was removed meanwhile: the next batch knows.
            return;
        }
        var charsPerToken = await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, batch.Language, ct);
        var part = new Part(batch, target, charsPerToken, []);
        var (stored, wide) = await EmbedAsync(part, batch.Memories, ct);
        if (stored > 0)
        {
            _failures.TryRemove(batch.ProviderId, out _);
        }
        if (wide || part.Failed.Count == 0)
        {
            return;
        }
        if (stored == 0 && batch.Memories.Count > 1)
        {
            // Several inputs and not one worked (an outage answering errors, an error page): about the server, not its memories. None is marked,
            // so none waits on its own once the server is back.
            await BackOffAsync(batch, target.Version, part.Failed[^1].Code, ct);
            return;
        }
        // Others of the batch got through (or it was one memory alone): what failed alone is the memory's own.
        foreach (var (memoryId, code) in part.Failed)
        {
            // Recorded only while the provider is as the batch read it (its version): a save meanwhile gives the memory a fresh chance.
            await vectors.FailedAsync(memoryId, target.Key, target.Version, code, clock.GetUtcNow(), options.Value.EmbeddingRetryDelay, ct);
            // The id and code only: the memory is story text, the provider's message remote text.
            logger.LogWarning("Memory {Memory} of adventure {Adventure} could not be embedded ({Code}); it is skipped for a while.", memoryId,
                batch.AdventureId, code);
        }
    }

    /// <summary>
    /// What a batch's calls share: the batch, the endpoint as read before the first call (with its version), the characters per token, and the
    /// memories that failed alone so far, recorded only once the batch is done.
    /// </summary>
    private sealed record Part(EmbeddingBatch Batch, EmbeddingTarget Target, double CharsPerToken, List<(long Id, string Code)> Failed);

    /// <summary>
    /// Embeds <paramref name="memories"/> in one call; if it fails for a reason that may be one input's, each half on its own, down to single
    /// memories, whose failures are collected in the part. Returns how many vectors were stored, and whether a failure about the whole endpoint
    /// stopped it.
    /// </summary>
    private async Task<(int Stored, bool ProviderWide)> EmbedAsync(Part part, IReadOnlyList<(long Id, string Text)> memories, CancellationToken ct)
    {
        var (batch, target) = (part.Batch, part.Target);
        var outcome = await llm.TryEmbedAsync(target, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Embedding, batch.AdventureId),
            [.. memories.Select(m => EmbeddingTexts.Document(target.Prefix, m.Text, part.CharsPerToken))], options.Value.EmbeddingCallTimeout, ct);
        if (outcome.Vectors is { } made)
        {
            return (await vectors.SaveAsync(batch.AdventureId, target.Key, memories.Select((m, i) => (m.Id, made[i])), ct), false);
        }
        var code = outcome.Code!;
        if (outcome.ProviderWide)
        {
            await BackOffAsync(batch, target.Version, code, ct);
            return (0, true);
        }
        if (memories.Count == 1)
        {
            part.Failed.Add((memories[0].Id, code));
            return (0, false);
        }
        var half = memories.Count / 2;
        var first = await EmbedAsync(part, [.. memories.Take(half)], ct);
        if (first.ProviderWide)
        {
            return first;
        }
        var second = await EmbedAsync(part, [.. memories.Skip(half)], ct);
        return (first.Stored + second.Stored, second.ProviderWide);
    }

    /// <summary>
    /// Leaves the provider alone for the retry delay after a failure about its whole endpoint, unless it was saved since the batch read it (its
    /// embeddings <paramref name="version"/> moved on): then its new settings get their chance at once. The version is read again after the rest
    /// is set, so a save committed meanwhile (whose kick may have come first) still undoes it.
    /// </summary>
    private async Task BackOffAsync(EmbeddingBatch batch, long version, string code, CancellationToken ct)
    {
        if (await providers.GetEmbeddingVersionAsync(batch.ProviderId, ct) != version)
        {
            return;
        }
        Rest(batch.ProviderId, options.Value.EmbeddingRetryDelay);
        if (await providers.GetEmbeddingVersionAsync(batch.ProviderId, ct) != version)
        {
            _restUntil.TryRemove(batch.ProviderId, out _);
            return;
        }
        _failures[batch.ProviderId] = new EmbeddingFailure(code, clock.GetUtcNow(), version);
        // The code only: the provider's message is remote text, the memories are story text.
        logger.LogWarning("Embedding {Count} memories of adventure {Adventure} failed ({Code}); provider {Provider} is tried again in {Delay}.",
            batch.Memories.Count, batch.AdventureId, code, batch.ProviderId, options.Value.EmbeddingRetryDelay);
    }

    private static string Describe(Exception ex) => ex is SqliteException sqlite ? $"SQLite error {sqlite.SqliteErrorCode}" : ex.GetType().Name;
}

/// <summary>
/// The embeddings' similarity of a DM turn's retrieval (#24, <see cref="ISemanticRelevance"/>, ADR-0029). When the adventure's provider has an
/// embeddings endpoint and some of the adventure's memories have vectors of its current model, dimension and scheme, it embeds the query (with
/// the query prefix) as an interactive LLM job in the provider's embeddings lane, purpose <c>embedding</c>, bounded by
/// <c>GhostQuill:EmbeddingQueryTimeout</c> from the moment it is queued, and compares it with those vectors by brute force. Otherwise, and when the
/// call fails, times out, or answers with the wrong dimension or another model, and when the database fails, it answers nothing, and the retrieval
/// is the full-text one; a failure is logged by its code. The API key is decrypted only once there are vectors to compare.
/// </summary>
public sealed class EmbeddingRelevance(MemoryVectorStore vectors, ProviderStore providers, TokenCalibrationStore calibration, LlmGateway llm,
    TimeProvider clock, IOptions<GhostQuillOptions> options, ILogger<EmbeddingRelevance> logger) : ISemanticRelevance
{
    /// <summary>What the bound of the whole wait gives the call beyond its own cap: the call's own timeout is what the call log records.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);

    public async Task<IReadOnlyDictionary<long, double>> RelevanceAsync(MemoryQuery query, CancellationToken ct = default)
    {
        try
        {
            return await RelevanceOrFailureAsync(query, ct);
        }
        catch (SqliteException ex)
        {
            return Failed(query, $"sqlite_{ex.SqliteErrorCode}");
        }
    }

    private async Task<IReadOnlyDictionary<long, double>> RelevanceOrFailureAsync(MemoryQuery query, CancellationToken ct)
    {
        if (await providers.GetAdventureEmbeddingKeyAsync(query.AdventureId, ct) is not { } key || !await vectors.AnyAsync(query.AdventureId, key, ct))
        {
            return SemanticRelevance.None;
        }
        EmbeddingTarget? target;
        try
        {
            target = await providers.GetEmbeddingTargetAsync(key.ProviderId, ct);
        }
        catch (CryptographicException)
        {
            return Failed(query, EmbeddingErrors.ApiKeyUnreadable);
        }
        // Saved with other settings just now: the vectors found are not this endpoint's.
        if (target is null || target.Key != key || await providers.GetAsync(key.ProviderId, ct) is not { } provider)
        {
            return SemanticRelevance.None;
        }
        var charsPerToken = await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, query.Language, ct);
        var timeout = options.Value.EmbeddingQueryTimeout;
        using var bound = new CancellationTokenSource(timeout + Grace, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        EmbeddingOutcome outcome;
        try
        {
            outcome = await llm.TryEmbedAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.Embedding, query.AdventureId, query.Round),
                [EmbeddingTexts.Query(target.Prefix, query.Text, charsPerToken)], timeout, wait.Token, capIncludesQueue: true);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Failed(query, LlmErrors.Timeout);
        }
        return outcome.Vectors is { } made
            ? await vectors.SimilaritiesAsync(query.AdventureId, key, made[0], ct)
            : Failed(query, outcome.Code!);
    }

    private IReadOnlyDictionary<long, double> Failed(MemoryQuery query, string code)
    {
        // The code only: the query is story text, the provider's message remote text.
        logger.LogWarning("The query of round {Round} of adventure {Adventure} could not be embedded ({Code}); its retrieval goes on without embeddings.",
            query.Round, query.AdventureId, code);
        return SemanticRelevance.None;
    }
}
