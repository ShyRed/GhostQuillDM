using System.Text.RegularExpressions;

namespace GhostQuillDM.Llm;

/// <summary>The request parameter that caps a reply.</summary>
public enum TokenCapParameter
{
    /// <summary><c>max_tokens</c>, the long-standing name, which the servers tried so far (LM Studio, Anthropic) take: sent first.</summary>
    MaxTokens,

    /// <summary><c>max_completion_tokens</c>, for models that refuse <c>max_tokens</c> (reported of OpenAI's o-series and GPT-5, #82).</summary>
    MaxCompletionTokens,
}

/// <summary>
/// A call's token cap (null: none) and the parameter it is sent in (ADR-0020). Reasoning tokens count toward it in either.
/// <see cref="Repeated"/>: the call is not to be repeated with the other parameter (again), so a refusal is final.
/// </summary>
public readonly partial record struct TokenCap(int? Tokens, TokenCapParameter Parameter = TokenCapParameter.MaxTokens, bool Repeated = false)
{
    private const string UnsupportedParameter = "unsupported_parameter";

    /// <summary>The same cap in the other parameter, for the one repeat.</summary>
    internal TokenCap InOtherParameter() =>
        new(Tokens, Parameter == TokenCapParameter.MaxTokens ? TokenCapParameter.MaxCompletionTokens : TokenCapParameter.MaxTokens, Repeated: true);

    /// <summary>
    /// Whether the call failed only because the server does not take this cap's parameter, and is worth repeating with the other one: an HTTP 400
    /// or 422 that names the parameter as the one it refuses, by the error's own fields (<c>param</c> with the code <c>unsupported_parameter</c>) or,
    /// where a server leaves those out or empty, in words ("Unsupported parameter: 'max_tokens' …", "max_tokens is not supported", "does not support
    /// max_tokens"). A 400 about the cap's value ("max_tokens is too large"), about another parameter, or about anything else is not.
    /// </summary>
    internal bool IsRefusedBy(LlmException failure)
    {
        if (Tokens is null || Repeated || failure is not { Code: LlmErrors.HttpError, Status: 400 or 422 })
        {
            return false;
        }
        var name = Parameter == TokenCapParameter.MaxTokens ? "max_tokens" : "max_completion_tokens";
        return Blamed(failure) is { } parameter
            ? parameter == name && (failure.ProviderCode == UnsupportedParameter || Names(failure.Message, name))
            : Names(failure.Message, name);
    }

    /// <summary>The parameter the error's <c>param</c> blames; null also for the empty string or the "None" some gateways write when they know of none.</summary>
    private static string? Blamed(LlmException failure) =>
        failure.ProviderParameter?.Trim() is { Length: > 0 } parameter
        && !parameter.Equals("none", StringComparison.OrdinalIgnoreCase) && !parameter.Equals("null", StringComparison.OrdinalIgnoreCase)
            ? parameter
            : null;

    private static bool Names(string message, string parameter) => Refusal().Match(message) is { Success: true } refusal && refusal.Groups["name"].Value == parameter;

    /// <summary>Either parameter's name, in quotes or backticks or bare.</summary>
    private const string Name = """[`'"]?\b(?<name>max_(completion_)?tokens)\b(?>[`'"]?)""";

    /// <summary>Not a limit on the value: "is not supported above 400".</summary>
    private const string NotOfValue = "(?! (above|over|of|greater|larger|higher|more) )";

    /// <summary>A server's words for "this parameter is not supported"; the first parameter so named is the refused one, a second its replacement.</summary>
    [GeneratedRegex(
        "((unsupported|unknown|unrecognized)( request)? (parameter|argument|field)( supplied)?:? ?" + Name
        + "|" + Name + "( parameter)? is (not supported|unsupported)"
        + "|does not support( the)?( parameter)? " + Name + ")" + NotOfValue,
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Refusal();
}
