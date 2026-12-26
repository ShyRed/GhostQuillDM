using System.Net;
using System.Net.Http.Json;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record CallRow(
    long Id, DateTimeOffset At, string Purpose, long ProviderId, string? ProviderName, string RequestedModel, string? AnsweringModel,
    bool ModelSubstituted, int? Round, int? Attempt, bool Retry, string? JsonMode, int? PromptTokens, int? CompletionTokens,
    int? ReasoningTokens, bool UsageEstimated, long LatencyMs, long? FirstTokenMs, string Outcome);
public sealed record UsageRow(long Calls, long PromptTokens, long CompletionTokens, long ReasoningTokens, long EstimatedCalls);
public sealed record CallPageRow(long? AdventureId, string? AdventureTitle, int RetentionDays, UsageRow? Usage, List<CallRow> Calls, long? Next);
public sealed record MessageRow(string Role, string Content);
public sealed record CallDetailRow(
    CallRow Call, long? AdventureId, string? AdventureTitle, long QueuedMs, int? MaxTokens, string? FinishReason, int? HttpStatus, string? Error,
    List<MessageRow> Messages, string Response, string? Reasoning);

/// <summary>The admins' call log inspector (#16).</summary>
public static class CallLogApi
{
    /// <summary>The newest page of an adventure's calls (or, without an adventure, of the provider tests).</summary>
    public static async Task<CallPageRow> CallsOk(this HttpClient admin, long? adventureId = null, long? before = null)
    {
        var url = adventureId is { } id ? $"/api/admin/adventures/{id}/calls" : "/api/admin/calls";
        var response = await admin.GetAsync(before is { } cursor ? $"{url}?before={cursor}" : url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CallPageRow>())!;
    }

    public static async Task<CallDetailRow> CallOk(this HttpClient admin, long id)
    {
        var response = await admin.GetAsync($"/api/admin/calls/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CallDetailRow>())!;
    }

    /// <summary>
    /// Waits until the call log shows at least <paramref name="count"/> calls of the adventure (null: provider tests), as it is written in
    /// the background, and returns them oldest first.
    /// </summary>
    public static async Task<List<CallRow>> WaitForCallsAsync(this HttpClient admin, long? adventureId, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            var page = await admin.CallsOk(adventureId);
            if (page.Calls.Count >= count)
            {
                return [.. page.Calls.AsEnumerable().Reverse()];
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The call log holds {page.Calls.Count} calls, not {count}.");
            }
            await Task.Delay(25);
        }
    }
}
