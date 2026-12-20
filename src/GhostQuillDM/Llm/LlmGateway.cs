using System.Runtime.CompilerServices;

namespace GhostQuillDM.Llm;

/// <summary>
/// How the rest of the app calls a model: every call waits its turn in the provider's job queue, then streams from the client.
/// </summary>
public sealed class LlmGateway(LlmClient client, LlmJobQueue queue, TimeProvider clock)
{
    /// <summary>
    /// Queues a chat completion as an LLM job and streams the reply once it runs. The job holds its provider slot until the
    /// stream ends or is disposed, so consume it with <c>await foreach</c>.
    /// <list type="bullet">
    /// <item><paramref name="maxTokens"/>, if given, caps the reply's length.</item>
    /// <item><paramref name="callTimeout"/>, if given, caps how long the call may run once it has left the queue; past it, the call
    /// fails with the code <c>timeout</c>. The wait in the queue does not count: it depends on other callers, and only cancelling
    /// <paramref name="ct"/> ends it.</item>
    /// </list>
    /// </summary>
    public IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(LlmTarget target, LlmJobPriority priority, long? adventureId,
        IReadOnlyList<ChatMessage> messages, int? maxTokens = null, TimeSpan? callTimeout = null, CancellationToken ct = default) =>
        queue.StreamAsync(new LlmJob(target.ProviderId, priority, adventureId),
            token => callTimeout is { } limit
                ? TimedAsync(target.Endpoint, messages, maxTokens, limit, token)
                : client.StreamChatAsync(target.Endpoint, messages, maxTokens, token),
            ct);

    /// <summary>Streams the call, starting its clock now (it has just left the queue).</summary>
    private async IAsyncEnumerable<LlmStreamEvent> TimedAsync(LlmEndpoint endpoint, IReadOnlyList<ChatMessage> messages, int? maxTokens,
        TimeSpan limit, [EnumeratorCancellation] CancellationToken ct)
    {
        using var timer = new CancellationTokenSource(limit, clock);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await using var events = client.StreamChatAsync(endpoint, messages, maxTokens, call.Token).GetAsyncEnumerator(call.Token);
        while (true)
        {
            try
            {
                if (!await events.MoveNextAsync())
                {
                    yield break;
                }
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new LlmException(LlmErrors.Timeout, $"The call took longer than {limit.TotalMinutes:0.#} minutes.");
            }
            yield return events.Current;
        }
    }
}
