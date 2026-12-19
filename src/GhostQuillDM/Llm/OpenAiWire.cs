using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhostQuillDM.Llm;

// Wire format of the OpenAI-compatible /chat/completions API (snake_case).

public sealed record ChatMessage(string Role, string Content);

public sealed record ChatCompletionRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    bool Stream,
    StreamOptions? StreamOptions = null,
    double? Temperature = null,
    int? MaxTokens = null);

public sealed record StreamOptions(bool IncludeUsage);

public sealed record ChatCompletionChunk(
    List<ChunkChoice>? Choices,
    TokenUsage? Usage,
    WireError? Error);

public sealed record ChunkChoice(int Index, ChunkDelta? Delta, string? FinishReason);

public sealed record ChunkDelta(string? Role, string? Content);

public sealed record TokenUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

/// <summary>Error object, either as an HTTP error body or (llama.cpp) inside an HTTP 200 stream.</summary>
public sealed record WireError(string? Message, string? Type, JsonElement? Code);

public sealed record WireErrorEnvelope(WireError? Error);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChatCompletionRequest))]
[JsonSerializable(typeof(ChatCompletionChunk))]
[JsonSerializable(typeof(WireErrorEnvelope))]
internal sealed partial class OpenAiJsonContext : JsonSerializerContext;
