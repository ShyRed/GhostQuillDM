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
    int? MaxTokens = null,
    ResponseFormat? ResponseFormat = null,
    int? MaxCompletionTokens = null);

public sealed record StreamOptions(bool IncludeUsage);

/// <summary><c>response_format</c>: <c>json_schema</c> (with <see cref="JsonSchema"/>) or <c>json_object</c>.</summary>
public sealed record ResponseFormat(string Type, JsonSchemaFormat? JsonSchema = null);

/// <summary>The <c>json_schema</c> of a <see cref="ResponseFormat"/>; <see cref="Schema"/> is the schema document itself.</summary>
public sealed record JsonSchemaFormat(string Name, bool Strict, JsonElement Schema);

public sealed record ChatCompletionChunk(
    string? Model,
    List<ChunkChoice>? Choices,
    TokenUsage? Usage,
    WireError? Error);

public sealed record ChunkChoice(int Index, ChunkDelta? Delta, string? FinishReason);

/// <summary>A piece of the reply; reasoning models (LM Studio, llama.cpp) send their thinking as <c>reasoning_content</c> first.</summary>
public sealed record ChunkDelta(string? Role, string? Content, string? ReasoningContent = null);

/// <summary>
/// Token counts of a call. <see cref="CompletionTokens"/> includes a reasoning model's thinking, which
/// <see cref="CompletionTokensDetails"/> gives apart where the server reports it.
/// </summary>
public sealed record TokenUsage(int PromptTokens, int CompletionTokens, int TotalTokens, CompletionTokensDetails? CompletionTokensDetails = null);

public sealed record CompletionTokensDetails(int? ReasoningTokens);

/// <summary>A non-streamed completion. Some servers answer HTTP 200 with only an <see cref="Error"/> (LM Studio for a wrong path).</summary>
public sealed record ChatCompletionResponse(
    string? Model,
    List<CompletionChoice>? Choices,
    TokenUsage? Usage,
    WireError? Error);

public sealed record CompletionChoice(int Index, CompletionMessage? Message, string? FinishReason);

public sealed record CompletionMessage(string? Role, string? Content, string? ReasoningContent = null);

/// <summary>
/// Error object, either as an HTTP error body or (llama.cpp) inside an HTTP 200 stream. Servers also send <c>"error"</c> as a bare
/// string (LM Studio), which becomes the <see cref="Message"/>.
/// </summary>
[JsonConverter(typeof(WireErrorConverter))]
public sealed record WireError(string? Message, string? Type, JsonElement? Code, string? Param = null);

public sealed record WireErrorEnvelope(WireError? Error);

/// <summary>Reads <see cref="WireError"/> from an object (<c>message</c>, <c>type</c>, <c>code</c>, <c>param</c>) or from a bare string.</summary>
public sealed class WireErrorConverter : JsonConverter<WireError>
{
    public override WireError? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return new WireError(reader.GetString(), null, null);
            case JsonTokenType.StartObject:
                break;
            default:
                // A number or array: keep its raw text as the message rather than fail on an error we cannot read.
                using (var other = JsonDocument.ParseValue(ref reader))
                {
                    return new WireError(other.RootElement.GetRawText(), null, null);
                }
        }

        string? message = null;
        string? type = null;
        JsonElement? code = null;
        string? param = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString();
            reader.Read();
            switch (name)
            {
                case "message":
                    message = reader.TokenType == JsonTokenType.String ? reader.GetString() : RawText(ref reader);
                    break;
                case "type" when reader.TokenType == JsonTokenType.String:
                    type = reader.GetString();
                    break;
                case "code":
                    code = JsonElement.ParseValue(ref reader);
                    break;
                case "param" when reader.TokenType == JsonTokenType.String:
                    param = reader.GetString();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return new WireError(message, type, code, param);
    }

    private static string RawText(ref Utf8JsonReader reader)
    {
        using var value = JsonDocument.ParseValue(ref reader);
        return value.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, WireError value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("message", value.Message);
        writer.WriteString("type", value.Type);
        if (value.Code is { } code)
        {
            writer.WritePropertyName("code");
            code.WriteTo(writer);
        }
        if (value.Param is { } param)
        {
            writer.WriteString("param", param);
        }
        writer.WriteEndObject();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChatCompletionRequest))]
[JsonSerializable(typeof(ChatCompletionChunk))]
[JsonSerializable(typeof(ChatCompletionResponse))]
[JsonSerializable(typeof(WireErrorEnvelope))]
[JsonSerializable(typeof(List<ChatMessage>))]
internal sealed partial class OpenAiJsonContext : JsonSerializerContext;
