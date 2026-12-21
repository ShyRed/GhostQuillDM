using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Llm;

/// <summary>
/// An LLM provider as admins configure it (spec §7). <see cref="UtilityContextSize"/> is the utility model's own context size (#19), null when
/// it has the provider's <see cref="ContextSize"/>; condensing, the tag extraction and the Archivist size their prompts by
/// <see cref="UtilityContext"/>. The <c>Embedding</c> fields are its optional embeddings endpoint (#24, ADR-0029): none while
/// <see cref="EmbeddingModel"/> is null.
/// </summary>
public sealed record Provider(
    long Id,
    string Name,
    string BaseUrl,
    bool HasApiKey,
    string NarrationModel,
    string? UtilityModel,
    int ContextSize,
    int MaxParallel,
    int? UtilityContextSize = null,
    string? EmbeddingBaseUrl = null,
    bool HasEmbeddingApiKey = false,
    string? EmbeddingModel = null,
    int? EmbeddingDimension = null,
    string EmbeddingPrefix = EmbeddingPrefixes.None,
    [property: System.Text.Json.Serialization.JsonIgnore] long EmbeddingVersion = 0)
{
    /// <summary>The model background work runs on: the utility model, or the narration model when none is named.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UtilityModelOrNarration => UtilityModel ?? NarrationModel;

    /// <summary>The utility model's context size: its own, or the provider's.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int UtilityContext => UtilityContextSize ?? ContextSize;
}

/// <summary>One model of a provider, which provider's job queue its calls wait in, and the provider's name (for the call log).</summary>
public sealed record LlmTarget(long ProviderId, LlmEndpoint Endpoint, string ProviderName = "");

/// <summary>
/// A provider as saved, and whether the save forgot its embeddings key (#24): the endpoint moved to another server and no new key was given, so
/// the stored one, entered for the old server, is no longer sent anywhere.
/// </summary>
public sealed record ProviderSaved(Provider Provider, bool EmbeddingKeyForgotten);

public sealed record ProviderInput(
    string? Name,
    string? BaseUrl,
    string? ApiKey,
    bool ClearApiKey,
    string? NarrationModel,
    string? UtilityModel,
    int? ContextSize,
    int? MaxParallel,
    int? UtilityContextSize = null,
    string? EmbeddingBaseUrl = null,
    string? EmbeddingApiKey = null,
    bool ClearEmbeddingApiKey = false,
    string? EmbeddingModel = null,
    int? EmbeddingDimension = null,
    string? EmbeddingPrefix = null);

/// <summary>LLM providers configured by admins. API keys are encrypted at rest with Data Protection.</summary>
public sealed class ProviderStore(Db db, IDataProtectionProvider dataProtection, TimeProvider clock)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("GhostQuillDM.Providers.ApiKey.v1");

    private readonly IDataProtector _embeddingProtector = dataProtection.CreateProtector("GhostQuillDM.Providers.EmbeddingApiKey.v1");

    private const string Columns = "id, name, base_url, api_key_protected, narration_model, utility_model, context_size, max_parallel, utility_context_size, "
        + "embedding_base_url, embedding_api_key_protected, embedding_model, embedding_dimension, embedding_prefix, embedding_version";

    /// <summary>The largest embedding dimension a provider may name (OpenAI's largest model has 3,072, the largest open ones 4,096).</summary>
    public const int MaxEmbeddingDimension = 8192;

    public static bool IsValid(ProviderInput input) =>
        !string.IsNullOrWhiteSpace(input.Name)
        && !string.IsNullOrWhiteSpace(input.NarrationModel)
        && Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && input.ContextSize is null or (>= 1024 and <= 2_000_000)
        && input.UtilityContextSize is null or (>= 1024 and <= 2_000_000)
        && input.MaxParallel is null or (>= 1 and <= 64);

    /// <summary>
    /// Whether the optional embeddings endpoint is valid (#24): a base URL, if given, is absolute http(s); a model needs a dimension of 1 to
    /// <see cref="MaxEmbeddingDimension"/>; the prefix scheme is one of <see cref="EmbeddingPrefixes"/>. Without a model the endpoint is off.
    /// </summary>
    public static bool IsValidEmbeddings(ProviderInput input) =>
        IsValidEmbeddingUrl(input.EmbeddingBaseUrl)
        && (input.EmbeddingDimension is { } dimension ? IsValidDimension(dimension) : string.IsNullOrWhiteSpace(input.EmbeddingModel))
        && EmbeddingPrefixes.IsKnown(input.EmbeddingPrefix ?? EmbeddingPrefixes.None);

    /// <summary>No URL of its own (the provider's), or an absolute http(s) one.</summary>
    private static bool IsValidEmbeddingUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) || (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");

    private static bool IsValidDimension(int dimension) => dimension is >= 1 and <= MaxEmbeddingDimension;

    public async Task<List<Provider>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {Columns} FROM providers ORDER BY name, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<Provider>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    public async Task<Provider?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {Columns} FROM providers WHERE id = $id").With("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>The narration model endpoint with its decrypted API key, for making calls.</summary>
    public Task<LlmTarget?> GetNarrationTargetAsync(long id, CancellationToken ct = default) => TargetAsync(id, "narration_model", ct);

    /// <summary>
    /// The utility model endpoint with its decrypted API key, for background work (condensing, later the Archivist); the narration
    /// model when the provider names no utility model (spec §7).
    /// </summary>
    public Task<LlmTarget?> GetUtilityTargetAsync(long id, CancellationToken ct = default) =>
        TargetAsync(id, "COALESCE(utility_model, narration_model)", ct);

    /// <summary>
    /// The endpoint of the model <paramref name="model"/> names. <paramref name="model"/> is one of the two constant column
    /// expressions above, never input, so building the SQL with it is safe.
    /// </summary>
    private async Task<LlmTarget?> TargetAsync(long id, string model, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT base_url, api_key_protected, {model}, name FROM providers WHERE id = $id")
            .With("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        var protectedKey = reader.GetNullableString(1);
        var endpoint = new LlmEndpoint(reader.GetString(0), protectedKey is null ? null : _protector.Unprotect(protectedKey), reader.GetString(2));
        return new LlmTarget(id, endpoint, reader.GetString(3));
    }

    /// <summary>The columns an embeddings endpoint is read from, of the provider <c>p</c>; and the condition that it has one.</summary>
    private const string EmbeddingColumns =
        "p.base_url, p.api_key_protected, p.name, p.embedding_base_url, p.embedding_api_key_protected, p.embedding_model, p.embedding_dimension, "
        + "p.embedding_prefix, p.embedding_version";

    private const string HasEmbeddings = "p.embedding_model IS NOT NULL AND p.embedding_dimension IS NOT NULL";

    /// <summary>
    /// The provider's embeddings endpoint with its decrypted API key (#24, ADR-0029), or null when the provider names no embedding model (or does
    /// not exist). Its base URL is its own, or the provider's. Its API key is its own; without one, the provider's chat key goes along only when the
    /// endpoint is on the provider's own origin (<see cref="SameOrigin"/>), so a separate server never receives it. Its own key is forgotten
    /// whenever the endpoint's server changes (<see cref="UpdateAsync"/>), so it never reaches another server either.
    /// </summary>
    public async Task<EmbeddingTarget?> GetEmbeddingTargetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {EmbeddingColumns} FROM providers p WHERE p.id = $id AND {HasEmbeddings}").With("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        var baseUrl = reader.GetString(0);
        var url = reader.GetNullableString(3) ?? baseUrl;
        var ownKey = reader.GetNullableString(4);
        var chatKey = reader.GetNullableString(1);
        var key = ownKey is not null ? _embeddingProtector.Unprotect(ownKey)
            : chatKey is not null && SameOrigin(url, baseUrl) ? _protector.Unprotect(chatKey)
            : null;
        return new EmbeddingTarget(id, reader.GetString(2), new LlmEndpoint(url, key, reader.GetString(5)), reader.GetInt32(6), reader.GetString(7),
            reader.GetInt64(8));
    }

    /// <summary>How often the provider has been saved (<c>embedding_version</c>), or null when it does not exist.</summary>
    public async Task<long?> GetEmbeddingVersionAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT embedding_version FROM providers WHERE id = $id").With("$id", id);
        return await command.ExecuteScalarAsync(ct) is long version ? version : null;
    }

    /// <summary>
    /// The key of the embeddings endpoint of the provider an adventure plays with (its provider, model, dimension and scheme), or null without one.
    /// Reads no API key: a DM turn decrypts it only once it knows there are vectors to compare.
    /// </summary>
    public async Task<VectorKey?> GetAdventureEmbeddingKeyAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT p.id, p.embedding_model, p.embedding_dimension, p.embedding_prefix FROM adventures a JOIN providers p ON p.id = a.provider_id
            WHERE a.id = $id AND {HasEmbeddings}
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new VectorKey(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)) : null;
    }

    /// <summary>Whether two base URLs name the same server: scheme, host and port.</summary>
    internal static bool SameOrigin(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var first) && Uri.TryCreate(b, UriKind.Absolute, out var second)
        && Uri.Compare(first, second, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>The provider's max parallel calls, read by the job queue when it first meets the provider.</summary>
    public async Task<int?> GetMaxParallelAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT max_parallel FROM providers WHERE id = $id").With("$id", id);
        return await command.ExecuteScalarAsync(ct) is long maxParallel ? (int)maxParallel : null;
    }

    public async Task<Provider> CreateAsync(ProviderInput input, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            INSERT INTO providers (name, base_url, api_key_protected, narration_model, utility_model, context_size, max_parallel, utility_context_size,
                embedding_base_url, embedding_api_key_protected, embedding_model, embedding_dimension, embedding_prefix, created_at)
            VALUES ($name, $url, $key, $narration, $utility, $context, $parallel, $utilityContext, $embeddingUrl, $embeddingKey, $embeddingModel,
                $embeddingDimension, $embeddingPrefix, $created)
            RETURNING id
            """);
        Bind(command, input);
        command.With("$key", string.IsNullOrEmpty(input.ApiKey) ? null : _protector.Protect(input.ApiKey));
        command.With("$embeddingKey", string.IsNullOrEmpty(input.EmbeddingApiKey) ? null : _embeddingProtector.Protect(input.EmbeddingApiKey));
        command.With("$created", clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        var id = (long)(await command.ExecuteScalarAsync(ct))!;
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// Saves the provider. In the same transaction, the memory vectors it made that its embedding model, dimension and prefix scheme no longer make
    /// are deleted (#24, ADR-0029): retrieval would never compare them again, and the memories are embedded again in the background. Its
    /// embeddings version goes up, so the memories whose own embedding failed are tried again, and a call made before the save counts for nothing.
    /// </summary>
    public async Task<ProviderSaved?> UpdateAsync(long id, ProviderInput input, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var keySql = input.ClearApiKey ? ", api_key_protected = NULL"
            : string.IsNullOrEmpty(input.ApiKey) ? string.Empty
            : ", api_key_protected = $key";
        // The embeddings key goes to the server it was entered for only: when the endpoint's server changes (its own URL, or the provider's when it
        // has none) and no new key is given, the stored one is forgotten rather than sent to the new server.
        var before = await EmbeddingOriginAsync(connection, transaction, id, ct);
        var serverChanged = before is { } was && !SameOrigin(was.Url, EmbeddingUrl(input.EmbeddingBaseUrl, input.BaseUrl!));
        var embeddingKeySql = !string.IsNullOrEmpty(input.EmbeddingApiKey) && !input.ClearEmbeddingApiKey ? ", embedding_api_key_protected = $embeddingKey"
            : input.ClearEmbeddingApiKey || serverChanged ? ", embedding_api_key_protected = NULL"
            : string.Empty;
        await using (var command = connection.Command(
            $"""
            UPDATE providers SET name = $name, base_url = $url, narration_model = $narration, utility_model = $utility,
                context_size = $context, max_parallel = $parallel, utility_context_size = $utilityContext, embedding_base_url = $embeddingUrl,
                embedding_model = $embeddingModel, embedding_dimension = $embeddingDimension, embedding_prefix = $embeddingPrefix,
                embedding_version = embedding_version + 1{keySql}{embeddingKeySql}
            WHERE id = $id
            """, transaction).With("$id", id))
        {
            Bind(command, input);
            if (keySql.Contains("$key", StringComparison.Ordinal))
            {
                command.With("$key", _protector.Protect(input.ApiKey!));
            }
            if (embeddingKeySql.Contains("$embeddingKey", StringComparison.Ordinal))
            {
                command.With("$embeddingKey", _embeddingProtector.Protect(input.EmbeddingApiKey!));
            }
            if (await command.ExecuteNonQueryAsync(ct) == 0)
            {
                return null;
            }
        }
        await using (var stale = connection.Command(
            """
            DELETE FROM memory_vectors WHERE provider_id = $id AND NOT EXISTS (SELECT 1 FROM providers p WHERE p.id = $id
                AND p.embedding_model IS memory_vectors.model AND p.embedding_dimension IS memory_vectors.dimension AND p.embedding_prefix = memory_vectors.prefix)
            """, transaction).With("$id", id))
        {
            await stale.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        var forgotten = serverChanged && before!.Value.HasKey && string.IsNullOrEmpty(input.EmbeddingApiKey) && !input.ClearEmbeddingApiKey;
        return await GetAsync(id, ct) is { } provider ? new ProviderSaved(provider, forgotten) : null;
    }

    /// <summary>The URL the embeddings endpoint is called at: its own, or the provider's.</summary>
    private static string EmbeddingUrl(string? embeddingBaseUrl, string baseUrl) =>
        string.IsNullOrWhiteSpace(embeddingBaseUrl) ? baseUrl.Trim() : embeddingBaseUrl.Trim();

    /// <summary>
    /// The URL the provider's embeddings endpoint is called at now and whether it has a key of its own, or null when the provider does not exist.
    /// </summary>
    private static async Task<(string Url, bool HasKey)?> EmbeddingOriginAsync(SqliteConnection connection, SqliteTransaction transaction, long id,
        CancellationToken ct)
    {
        await using var find = connection.Command("SELECT base_url, embedding_base_url, embedding_api_key_protected IS NOT NULL FROM providers WHERE id = $id",
            transaction).With("$id", id);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (EmbeddingUrl(reader.GetNullableString(1), reader.GetString(0)), reader.GetBoolean(2)) : null;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM providers WHERE id = $id").With("$id", id);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    private static void Bind(SqliteCommand command, ProviderInput input) => command
        .With("$name", input.Name!.Trim())
        .With("$url", input.BaseUrl!.Trim())
        .With("$narration", input.NarrationModel!.Trim())
        .With("$utility", string.IsNullOrWhiteSpace(input.UtilityModel) ? null : input.UtilityModel.Trim())
        .With("$context", input.ContextSize ?? 8192)
        .With("$parallel", input.MaxParallel ?? 1)
        .With("$utilityContext", input.UtilityContextSize)
        .With("$embeddingUrl", string.IsNullOrWhiteSpace(input.EmbeddingBaseUrl) ? null : input.EmbeddingBaseUrl.Trim())
        .With("$embeddingModel", string.IsNullOrWhiteSpace(input.EmbeddingModel) ? null : input.EmbeddingModel.Trim())
        .With("$embeddingDimension", input.EmbeddingDimension)
        .With("$embeddingPrefix", input.EmbeddingPrefix ?? EmbeddingPrefixes.None);

    private static Provider Read(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        Name: r.GetString(1),
        BaseUrl: r.GetString(2),
        HasApiKey: !r.IsDBNull(3),
        NarrationModel: r.GetString(4),
        UtilityModel: r.GetNullableString(5),
        ContextSize: r.GetInt32(6),
        MaxParallel: r.GetInt32(7),
        UtilityContextSize: r.IsDBNull(8) ? null : r.GetInt32(8),
        EmbeddingBaseUrl: r.GetNullableString(9),
        HasEmbeddingApiKey: !r.IsDBNull(10),
        EmbeddingModel: r.GetNullableString(11),
        EmbeddingDimension: r.IsDBNull(12) ? null : r.GetInt32(12),
        EmbeddingPrefix: r.GetString(13),
        EmbeddingVersion: r.GetInt64(14));
}
