using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Llm;

/// <summary>
/// An LLM provider as admins configure it (spec §7). <see cref="UtilityContextSize"/> is the utility model's own context size (#19), null when
/// it has the provider's <see cref="ContextSize"/>; condensing, the tag extraction and the Archivist size their prompts by
/// <see cref="UtilityContext"/>.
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
    int? UtilityContextSize = null)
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

public sealed record ProviderInput(
    string? Name,
    string? BaseUrl,
    string? ApiKey,
    bool ClearApiKey,
    string? NarrationModel,
    string? UtilityModel,
    int? ContextSize,
    int? MaxParallel,
    int? UtilityContextSize = null);

/// <summary>LLM providers configured by admins. API keys are encrypted at rest with Data Protection.</summary>
public sealed class ProviderStore(Db db, IDataProtectionProvider dataProtection, TimeProvider clock)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("GhostQuillDM.Providers.ApiKey.v1");

    private const string Columns = "id, name, base_url, api_key_protected, narration_model, utility_model, context_size, max_parallel, utility_context_size";

    public static bool IsValid(ProviderInput input) =>
        !string.IsNullOrWhiteSpace(input.Name)
        && !string.IsNullOrWhiteSpace(input.NarrationModel)
        && Uri.TryCreate(input.BaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && input.ContextSize is null or (>= 1024 and <= 2_000_000)
        && input.UtilityContextSize is null or (>= 1024 and <= 2_000_000)
        && input.MaxParallel is null or (>= 1 and <= 64);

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
                created_at)
            VALUES ($name, $url, $key, $narration, $utility, $context, $parallel, $utilityContext, $created)
            RETURNING id
            """);
        Bind(command, input);
        command.With("$key", string.IsNullOrEmpty(input.ApiKey) ? null : _protector.Protect(input.ApiKey));
        command.With("$created", clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        var id = (long)(await command.ExecuteScalarAsync(ct))!;
        return (await GetAsync(id, ct))!;
    }

    public async Task<Provider?> UpdateAsync(long id, ProviderInput input, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        var keySql = input.ClearApiKey ? ", api_key_protected = NULL"
            : string.IsNullOrEmpty(input.ApiKey) ? string.Empty
            : ", api_key_protected = $key";
        await using var command = connection.Command(
            $"""
            UPDATE providers SET name = $name, base_url = $url, narration_model = $narration, utility_model = $utility,
                context_size = $context, max_parallel = $parallel, utility_context_size = $utilityContext{keySql}
            WHERE id = $id
            """).With("$id", id);
        Bind(command, input);
        if (keySql.Contains("$key", StringComparison.Ordinal))
        {
            command.With("$key", _protector.Protect(input.ApiKey!));
        }
        return await command.ExecuteNonQueryAsync(ct) > 0 ? await GetAsync(id, ct) : null;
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
        .With("$utilityContext", input.UtilityContextSize);

    private static Provider Read(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        Name: r.GetString(1),
        BaseUrl: r.GetString(2),
        HasApiKey: !r.IsDBNull(3),
        NarrationModel: r.GetString(4),
        UtilityModel: r.GetNullableString(5),
        ContextSize: r.GetInt32(6),
        MaxParallel: r.GetInt32(7),
        UtilityContextSize: r.IsDBNull(8) ? null : r.GetInt32(8));
}
