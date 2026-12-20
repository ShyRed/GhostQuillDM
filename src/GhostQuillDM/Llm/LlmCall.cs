namespace GhostQuillDM.Llm;

/// <summary>
/// What an LLM call is for, as the call log records it (ADR-0020): its <see cref="Purpose"/> (<see cref="LlmPurposes"/>), the adventure
/// it belongs to (none for an admin's provider test), and for a DM turn the round and attempt. <see cref="Retry"/> marks a call that
/// repeats an earlier one: the automatic retry after a transient failure, or the JSON chat's retry with the validation error.
/// </summary>
public sealed record LlmCallInfo(string Purpose, long? AdventureId = null, int? Round = null, int? Attempt = null, bool Retry = false);

/// <summary>The purposes of LLM calls (<see cref="LlmCallInfo.Purpose"/>), as stored in the call log and shown to admins.</summary>
public static class LlmPurposes
{
    /// <summary>A round's DM turn (the first generation, the host's Retry, or the automatic retry of either).</summary>
    public const string DmTurn = "dm_turn";

    /// <summary>The host regenerating the latest DM turn (round 0 included).</summary>
    public const string Regeneration = "regeneration";

    /// <summary>The opening narration (round 0) written when the adventure starts.</summary>
    public const string Opening = "opening";

    /// <summary>The campaign bible written when the adventure starts.</summary>
    public const string Bible = "bible";

    /// <summary>Condensing a long action (#23).</summary>
    public const string Condense = "condense";

    /// <summary>An admin's provider test (streamed, or the structured-output test).</summary>
    public const string ProviderTest = "provider_test";
}

/// <summary>How a model name in a response is compared with the one requested.</summary>
public static class LlmModels
{
    /// <summary>
    /// Whether <paramref name="answered"/> names the model that was <paramref name="requested"/>: the same name in any case, the same name
    /// with a publisher prefix (<c>ibm/granite</c> for <c>granite</c>), a tag (<c>qwen3:latest</c>), or a dated snapshot
    /// (<c>gpt-4o-2024-08-06</c> for <c>gpt-4o</c>). Anything else is a substitution: LM Studio answers an unknown model id with the only
    /// model it has loaded, and the response's <c>model</c> is the only sign of it.
    /// </summary>
    public static bool Same(string requested, string answered)
    {
        if (string.Equals(requested, answered, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var slash = answered.LastIndexOf('/');
        var name = slash >= 0 && requested.IndexOf('/', StringComparison.Ordinal) < 0 ? answered[(slash + 1)..] : answered;
        if (string.Equals(requested, name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (name.Length <= requested.Length + 1 || !name.StartsWith(requested, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var rest = name.AsSpan(requested.Length);
        return rest[0] == ':' || (rest[0] == '-' && char.IsAsciiDigit(rest[1]));
    }
}
