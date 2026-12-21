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
/// and prefix scheme it was made with (<see cref="VectorKey"/>). Only vectors of one key are ever compared.
/// </summary>
public sealed class MemoryVectorStore(Db db)
{
    /// <summary>
    /// The newest memories (at most <paramref name="limit"/>) that lack a vector of their adventure's provider's current embedding model, dimension
    /// and scheme, all of one adventure: that of the newest such memory, so what was just archived goes first and a backfill of older memories
    /// follows. Finished adventures are left out (no DM turn reads their memory), as are the providers in <paramref name="excluded"/> (backing off
    /// after a failure). Null when there is nothing to embed.
    /// </summary>
    public async Task<EmbeddingBatch?> NextBatchAsync(IReadOnlyCollection<long> excluded, int limit, CancellationToken ct = default)
    {
        const string Missing = """
            FROM memories m JOIN adventures a ON a.id = m.adventure_id JOIN providers p ON p.id = a.provider_id
            WHERE a.state <> 'finished' AND p.embedding_model IS NOT NULL AND p.embedding_dimension IS NOT NULL
                AND p.id NOT IN (SELECT value FROM json_each($excluded))
                AND NOT EXISTS (SELECT 1 FROM memory_vectors v WHERE v.memory_id = m.id AND v.provider_id = p.id AND v.model = p.embedding_model
                    AND v.dimension = p.embedding_dimension AND v.prefix = p.embedding_prefix)
            """;
        var list = "[" + string.Join(",", excluded.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        long adventureId;
        long providerId;
        string language;
        await using (var newest = connection.Command($"SELECT m.adventure_id, p.id, a.language {Missing} ORDER BY m.id DESC LIMIT 1", transaction)
            .With("$excluded", list))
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
            .With("$excluded", list).With("$adventure", adventureId).With("$limit", limit))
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
    /// Stores the vectors of the adventure's memories, made with <paramref name="key"/>, in place of any vector they had; a memory dropped meanwhile
    /// (a rebuild) gets none.
    /// </summary>
    public async Task SaveAsync(long adventureId, VectorKey key, IEnumerable<(long MemoryId, float[] Vector)> vectors, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var (memoryId, vector) in vectors)
        {
            await using var save = connection.Command(
                """
                INSERT OR REPLACE INTO memory_vectors (memory_id, adventure_id, provider_id, model, dimension, prefix, vector)
                SELECT $memory, $adventure, $provider, $model, $dimension, $prefix, $vector
                WHERE EXISTS (SELECT 1 FROM memories WHERE id = $memory AND adventure_id = $adventure)
                    AND EXISTS (SELECT 1 FROM providers WHERE id = $provider)
                """, transaction)
                .With("$memory", memoryId).With("$adventure", adventureId).With("$provider", key.ProviderId).With("$model", key.Model)
                .With("$dimension", key.Dimension).With("$prefix", key.Prefix).With("$vector", Vectors.ToBlob(vector));
            await save.ExecuteNonQueryAsync(ct);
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
    private static SqliteCommand KeyCommand(SqliteConnection connection, string sql, long adventureId, VectorKey key) => connection.Command(
        string.Format(CultureInfo.InvariantCulture, sql,
            "adventure_id = $adventure AND provider_id = $provider AND model = $model AND dimension = $dimension AND prefix = $prefix"))
        .With("$adventure", adventureId).With("$provider", key.ProviderId).With("$model", key.Model).With("$dimension", key.Dimension)
        .With("$prefix", key.Prefix);
}

/// <summary>
/// Embeds memories in the background (#24, ADR-0029): told when a round has been archived (<see cref="Kick"/>), and every
/// <c>GhostQuill:EmbeddingSweepInterval</c>, it embeds the memories that lack a vector of their adventure's provider's current embedding model and
/// scheme, newest first, <see cref="BatchSize"/> to a call, one call every <c>GhostQuill:EmbeddingBatchInterval</c> at most while there are any:
/// new memories at once, older ones (a backfill, or after a model or scheme change) at that bounded rate. Each call is a background LLM job in the
/// provider's embeddings lane, purpose <c>embedding</c>, in the call log. A call that fails, or whose vectors have the wrong dimension or come
/// from another model, stores nothing, and its provider is left alone for <c>GhostQuill:EmbeddingRetryDelay</c> (until it is saved); its code is
/// logged, never text. Nothing it does reaches play.
/// </summary>
public sealed class MemoryEmbedder(MemoryVectorStore vectors, ProviderStore providers, TokenCalibrationStore calibration, LlmGateway llm,
    TimeProvider clock, IOptions<GhostQuillOptions> options, ILogger<MemoryEmbedder> logger) : BackgroundService
{
    /// <summary>The memories embedded in one call (a batch of 16 took 56 ms on LM Studio, research §3).</summary>
    public const int BatchSize = 16;

    private readonly Channel<bool> _kicks = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Until when a provider whose call failed is left alone.</summary>
    private readonly ConcurrentDictionary<long, DateTimeOffset> _backoff = new();

    /// <summary>
    /// There may be memories to embed: a round was archived, or a provider was saved (<paramref name="providerId"/>, which ends its back-off, as its
    /// settings may now work).
    /// </summary>
    public void Kick(long? providerId = null)
    {
        if (providerId is { } id)
        {
            _backoff.TryRemove(id, out _);
        }
        _kicks.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave the host's start: SQLite's async calls complete synchronously.
        await Task.Yield();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await DrainAsync(stoppingToken);
                await WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server is stopping.
        }
    }

    /// <summary>Waits for a kick or the sweep interval.</summary>
    private async Task WaitAsync(CancellationToken ct)
    {
        using var sweep = new CancellationTokenSource(options.Value.EmbeddingSweepInterval, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, sweep.Token);
        try
        {
            await _kicks.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Time for the sweep.
        }
    }

    /// <summary>Embeds batches while there are memories to embed, at the bounded rate. Never throws but for cancellation.</summary>
    private async Task DrainAsync(CancellationToken ct)
    {
        while (true)
        {
            bool more;
            try
            {
                more = await EmbedNextAsync(ct);
            }
            // Any failure (a busy database past its timeout): the embedder must outlive it, and tries again at the next sweep.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Embedding memories failed ({Error}); it is tried again later.",
                    ex is SqliteException sqlite ? $"SQLite error {sqlite.SqliteErrorCode}" : ex.GetType().Name);
                return;
            }
            if (!more)
            {
                return;
            }
            if (options.Value.EmbeddingBatchInterval > TimeSpan.Zero)
            {
                await Task.Delay(options.Value.EmbeddingBatchInterval, clock, ct);
            }
        }
    }

    /// <summary>Embeds the next batch, if any; whether there was one (stored, or failed and its provider backing off).</summary>
    internal async Task<bool> EmbedNextAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var excluded = _backoff.Where(b => b.Value > now).Select(b => b.Key).ToList();
        if (await vectors.NextBatchAsync(excluded, BatchSize, ct) is not { } batch)
        {
            return false;
        }
        EmbeddingTarget? target;
        try
        {
            target = await providers.GetEmbeddingTargetAsync(batch.ProviderId, ct);
        }
        catch (CryptographicException)
        {
            BackOff(batch, TurnErrors.ApiKeyUnreadable);
            return true;
        }
        if (target is null || await providers.GetAsync(batch.ProviderId, ct) is not { } provider)
        {
            // Its endpoint was removed meanwhile: the next batch knows.
            return true;
        }
        var charsPerToken = await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, batch.Language, ct);
        var inputs = batch.Memories.Select(m => EmbeddingTexts.Document(target.Prefix, m.Text, charsPerToken)).ToList();
        EmbeddingResult result;
        try
        {
            result = await llm.EmbedAsync(target, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Embedding, batch.AdventureId), inputs,
                options.Value.EmbeddingCallTimeout, ct);
        }
        catch (LlmException ex)
        {
            BackOff(batch, ex.Code);
            return true;
        }
        catch (HttpRequestException)
        {
            BackOff(batch, LlmErrors.ConnectionFailed);
            return true;
        }
        if (result.Problem is { } problem)
        {
            BackOff(batch, problem);
            return true;
        }
        await vectors.SaveAsync(batch.AdventureId, target.Key, batch.Memories.Select((m, i) => (m.Id, result.Vectors[i])), ct);
        return true;
    }

    private void BackOff(EmbeddingBatch batch, string code)
    {
        _backoff[batch.ProviderId] = clock.GetUtcNow() + options.Value.EmbeddingRetryDelay;
        // The code only: the provider's message is remote text, the memories are story text.
        logger.LogWarning("Embedding {Count} memories of adventure {Adventure} failed ({Code}); provider {Provider} is tried again in {Delay}.",
            batch.Memories.Count, batch.AdventureId, code, batch.ProviderId, options.Value.EmbeddingRetryDelay);
    }
}

/// <summary>
/// The semantic relevance of a DM turn's retrieval (#24, <see cref="ISemanticRelevance"/>, ADR-0029). When the adventure's provider has an
/// embeddings endpoint and some of the adventure's memories have vectors of its current model, dimension and scheme, it embeds the query (with
/// the query prefix) as an interactive LLM job in the provider's embeddings lane, purpose <c>embedding</c>, bounded by
/// <c>GhostQuill:EmbeddingQueryTimeout</c>, and compares it with those vectors by brute force. Otherwise, and when the call fails, times out, or
/// answers with the wrong dimension or another model, it answers nothing, and the retrieval is the full-text one; a failure is logged by its code.
/// </summary>
public sealed class EmbeddingRelevance(MemoryVectorStore vectors, ProviderStore providers, TokenCalibrationStore calibration, LlmGateway llm,
    TimeProvider clock, IOptions<GhostQuillOptions> options, ILogger<EmbeddingRelevance> logger) : ISemanticRelevance
{
    /// <summary>What the bound of the whole wait gives the call beyond its own cap, for the queue: the call's own timeout is what the call log records.</summary>
    private static readonly TimeSpan QueueGrace = TimeSpan.FromMilliseconds(250);

    private static readonly IReadOnlyDictionary<long, double> Nothing = new Dictionary<long, double>();

    public async Task<IReadOnlyDictionary<long, double>> RelevanceAsync(MemoryQuery query, CancellationToken ct = default)
    {
        EmbeddingTarget? target;
        try
        {
            target = await providers.GetAdventureEmbeddingTargetAsync(query.AdventureId, ct);
        }
        catch (CryptographicException)
        {
            return Failed(query, TurnErrors.ApiKeyUnreadable);
        }
        if (target is null || !await vectors.AnyAsync(query.AdventureId, target.Key, ct) || await providers.GetAsync(target.ProviderId, ct) is not { } provider)
        {
            return Nothing;
        }
        var charsPerToken = await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, query.Language, ct);
        var timeout = options.Value.EmbeddingQueryTimeout;
        using var bound = new CancellationTokenSource(timeout + QueueGrace, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        EmbeddingResult result;
        try
        {
            result = await llm.EmbedAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.Embedding, query.AdventureId, query.Round),
                [EmbeddingTexts.Query(target.Prefix, query.Text, charsPerToken)], timeout, wait.Token);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Failed(query, LlmErrors.Timeout);
        }
        catch (LlmException ex)
        {
            return Failed(query, ex.Code);
        }
        catch (HttpRequestException)
        {
            return Failed(query, LlmErrors.ConnectionFailed);
        }
        if (result.Problem is { } problem)
        {
            return Failed(query, problem);
        }
        return await vectors.SimilaritiesAsync(query.AdventureId, target.Key, result.Vectors[0], ct);
    }

    private IReadOnlyDictionary<long, double> Failed(MemoryQuery query, string code)
    {
        // The code only: the query is story text, the provider's message remote text.
        logger.LogWarning("The query of round {Round} of adventure {Adventure} could not be embedded ({Code}); its retrieval goes on without embeddings.",
            query.Round, query.AdventureId, code);
        return Nothing;
    }
}
