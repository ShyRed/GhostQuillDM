namespace GhostQuillDM.Llm;

/// <summary>
/// How the rest of the app calls a model: every call waits its turn in the provider's job queue, then streams from the client.
/// </summary>
public sealed class LlmGateway(LlmClient client, LlmJobQueue queue)
{
    /// <summary>
    /// Queues a chat completion as an LLM job and streams the reply once it runs. The job holds its provider slot until the
    /// stream ends or is disposed, so consume it with <c>await foreach</c>. <paramref name="maxTokens"/>, if given, caps the reply's length.
    /// </summary>
    public IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(LlmTarget target, LlmJobPriority priority, long? adventureId,
        IReadOnlyList<ChatMessage> messages, int? maxTokens = null, CancellationToken ct = default) =>
        queue.StreamAsync(new LlmJob(target.ProviderId, priority, adventureId),
            token => client.StreamChatAsync(target.Endpoint, messages, maxTokens, token), ct);
}
