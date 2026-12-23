using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhostQuillDM.Llm;

/// <summary>
/// A provider's embeddings endpoint (#24, spec §7, ADR-0029): where to call it, the dimension its vectors must have, and its prefix scheme
/// (<see cref="EmbeddingPrefixes"/>). <see cref="ProviderId"/> is also the lane of the job queue its calls wait in (the embeddings lane of that
/// provider, <see cref="LlmJob.Embeddings"/>). <see cref="Version"/>: how often the provider had been saved when it was read
/// (<c>embedding_version</c>).
/// </summary>
public sealed record EmbeddingTarget(long ProviderId, string ProviderName, LlmEndpoint Endpoint, int Dimension, string Prefix, long Version = 0)
{
    /// <summary>What a stored vector must have been made with to be compared with this endpoint's (ADR-0029): never mix models or schemes.</summary>
    public VectorKey Key => new(ProviderId, Endpoint.Model, Dimension, Prefix);
}

/// <summary>The provider, model, dimension and prefix scheme a memory vector was made with (<c>memory_vectors</c>).</summary>
public sealed record VectorKey(long ProviderId, string Model, int Dimension, string Prefix);

/// <summary>
/// The prefix schemes of embedding models (docs/research/local-llm-servers.md §3): <see cref="None"/>, or <see cref="Nomic"/>'s task prefixes,
/// <c>search_document: </c> before a stored memory and <c>search_query: </c> before a retrieval's query, as nomic-embed-text's card requires.
/// Prefixes shift cosine values, so the scheme is stored with each vector and vectors of different schemes are never compared.
/// </summary>
public static class EmbeddingPrefixes
{
    public const string None = "none";

    public const string Nomic = "nomic";

    public static bool IsKnown(string scheme) => scheme is None or Nomic;

    /// <summary>What goes before a memory's text.</summary>
    public static string Document(string scheme) => scheme == Nomic ? "search_document: " : "";

    /// <summary>What goes before a retrieval's query.</summary>
    public static string Query(string scheme) => scheme == Nomic ? "search_query: " : "";
}

/// <summary>The error codes of embedding calls besides those of <see cref="LlmErrors"/>.</summary>
public static class EmbeddingErrors
{
    /// <summary>A vector came back with another dimension than the provider's; it is stored nowhere and compared with nothing.</summary>
    public const string DimensionMismatch = "embedding_dimension_mismatch";

    /// <summary>Another model than the configured one answered (LM Studio answers an unknown id with the loaded one); its vectors are not used.</summary>
    public const string ModelSubstituted = "embedding_model_substituted";

    /// <summary>The provider has no embeddings endpoint.</summary>
    public const string NotConfigured = "embeddings_not_configured";

    /// <summary>The stored API key cannot be decrypted (the Data Protection keys are gone).</summary>
    public const string ApiKeyUnreadable = "api_key_unreadable";

    /// <summary>
    /// Whether a failed embeddings call says something about the whole endpoint rather than one of its inputs (ADR-0029): it cannot be reached or
    /// took too long, refuses the key or the model (HTTP 401, 403, 404), is busy or down behind a proxy (408, 429, 502, 503, 504), sends vectors
    /// of another dimension or another model's, its key cannot be read, or its provider was deleted. Anything else (another HTTP error, 500 included,
    /// an error in the reply, a vector of zeros) may be one input's, such as llama.cpp's HTTP 500 "input is too large to process": the batch is split to find it.
    /// </summary>
    public static bool IsProviderWide(string code, int? status) => code switch
    {
        LlmErrors.ConnectionFailed or LlmErrors.Timeout or LlmErrors.NoProvider or DimensionMismatch or ModelSubstituted or ApiKeyUnreadable => true,
        LlmErrors.HttpError => status is 401 or 403 or 404 or 408 or 429 or 502 or 503 or 504,
        _ => false,
    };
}

/// <summary>
/// What an embeddings call came to (<see cref="LlmGateway.TryEmbedAsync"/>): its vectors, or the code it failed with (<see cref="LlmErrors"/>,
/// <see cref="EmbeddingErrors"/>), the provider's message and HTTP status. <see cref="Result"/> is there also for a dimension mismatch or another
/// model, for the test to report; its vectors are then of no use.
/// </summary>
public sealed record EmbeddingOutcome(EmbeddingResult? Result, string? Code = null, string? Message = null, int? Status = null)
{
    /// <summary>The usable vectors, or null.</summary>
    public IReadOnlyList<float[]>? Vectors => Code is null ? Result?.Vectors : null;

    public bool ProviderWide => Code is { } code && EmbeddingErrors.IsProviderWide(code, Status);
}

/// <summary>
/// The vectors of one embeddings call, in input order, L2-normalised, the model that answered and what the server reported of its usage;
/// <see cref="Problem"/> is the code of a vector of the wrong dimension or a substituted model (<see cref="EmbeddingErrors"/>), null when the
/// vectors may be used. <see cref="Dimension"/> is the length of the first vector (0 without one).
/// </summary>
public sealed record EmbeddingResult(IReadOnlyList<float[]> Vectors, string? Model, string? Problem)
{
    public int Dimension => Vectors.Count == 0 ? 0 : Vectors[0].Length;
}

/// <summary>The vectors as the client read them, in input order, not yet checked or normalised.</summary>
public sealed record LlmEmbeddings(IReadOnlyList<float[]> Vectors, string? Model, TokenUsage? Usage);

// Wire format of the OpenAI-compatible /embeddings API (snake_case).

/// <summary>An embeddings request. Always a list of inputs and floats (LM Studio ignores <c>dimensions</c> and <c>encoding_format</c>).</summary>
public sealed record EmbeddingRequest(string Model, IReadOnlyList<string> Input);

/// <summary>An embeddings response; an HTTP 200 with only an <see cref="Error"/> is an error too.</summary>
public sealed record EmbeddingResponse(string? Model, List<EmbeddingData>? Data, TokenUsage? Usage, WireError? Error);

/// <summary>One vector of a response, with the index of its input.</summary>
public sealed record EmbeddingData(int Index, [property: JsonConverter(typeof(EmbeddingVectorConverter))] float[]? Embedding);

/// <summary>
/// Reads a vector as a list of numbers, or as base64 of little-endian float32 (what servers send for <c>encoding_format: base64</c>, which we never
/// ask for, but some send by default). A number too large for a float reads as infinity, which the check refuses.
/// </summary>
public sealed class EmbeddingVectorConverter : JsonConverter<float[]>
{
    public override float[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                var bytes = reader.GetBytesFromBase64();
                if (bytes.Length % 4 != 0)
                {
                    throw new JsonException("A base64 vector is not a whole number of floats.");
                }
                return [.. Enumerable.Range(0, bytes.Length / 4).Select(i => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 4, 4)))];
            case JsonTokenType.StartArray:
                var values = new List<float>(1024);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    values.Add(reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var number) ? (float)number
                        : throw new JsonException("A vector holds something other than a number."));
                }
                return [.. values];
            default:
                throw new JsonException("A vector is neither a list of numbers nor base64.");
        }
    }

    public override void Write(Utf8JsonWriter writer, float[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var number in value)
        {
            writer.WriteNumberValue(number);
        }
        writer.WriteEndArray();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EmbeddingRequest))]
[JsonSerializable(typeof(EmbeddingResponse))]
internal sealed partial class EmbeddingJsonContext : JsonSerializerContext;

/// <summary>
/// Vector arithmetic for the brute-force cosine of ADR-0011: L2 normalisation, the dot product (equal to the cosine of normalised vectors, done
/// with <see cref="Vector{T}"/>), and the float32 little-endian BLOBs of <c>memory_vectors</c>.
/// </summary>
public static class Vectors
{
    /// <summary>
    /// <paramref name="vector"/> scaled to length 1, or null when it cannot be: a value that is not finite, or all zeros. Servers send normalised
    /// vectors (LM Studio, llama.cpp), but nothing makes them, and the stored ones are compared by their dot product.
    /// </summary>
    public static float[]? Normalized(float[] vector)
    {
        if (vector.Length == 0 || !vector.All(float.IsFinite))
        {
            return null;
        }
        var length = Math.Sqrt(vector.Sum(v => (double)v * v));
        return length is > 0 and < double.PositiveInfinity ? [.. vector.Select(v => (float)(v / length))] : null;
    }

    /// <summary>The dot product of two vectors of the same length.</summary>
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException("The vectors differ in length.", nameof(b));
        }
        var sum = Vector<float>.Zero;
        var i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var wide = MemoryMarshal.Cast<float, Vector<float>>(a);
            var other = MemoryMarshal.Cast<float, Vector<float>>(b);
            for (var k = 0; k < wide.Length; k++)
            {
                sum += wide[k] * other[k];
            }
            i = wide.Length * Vector<float>.Count;
        }
        var total = Vector.Sum(sum);
        for (; i < a.Length; i++)
        {
            total += a[i] * b[i];
        }
        return total;
    }

    /// <summary>A vector as its BLOB: float32, little-endian.</summary>
    public static byte[] ToBlob(float[] vector)
    {
        var blob = new byte[vector.Length * 4];
        for (var i = 0; i < vector.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(i * 4), vector[i]);
        }
        return blob;
    }

    /// <summary>A BLOB read back as floats, into <paramref name="into"/> (of the BLOB's length / 4).</summary>
    public static void FromBlob(ReadOnlySpan<byte> blob, Span<float> into)
    {
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.Cast<byte, float>(blob).CopyTo(into);
            return;
        }
        for (var i = 0; i < into.Length; i++)
        {
            into[i] = BinaryPrimitives.ReadSingleLittleEndian(blob[(i * 4)..]);
        }
    }
}
