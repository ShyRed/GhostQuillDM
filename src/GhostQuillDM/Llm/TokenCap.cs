using System.Text.RegularExpressions;

namespace GhostQuillDM.Llm;

/// <summary>The request parameter that caps a reply.</summary>
public enum TokenCapParameter
{
    /// <summary><c>max_tokens</c>, which every local server takes: sent first.</summary>
    MaxTokens,

    /// <summary><c>max_completion_tokens</c>, for models that refuse <c>max_tokens</c> (reported of OpenAI's o-series and GPT-5, #82).</summary>
    MaxCompletionTokens,
}

/// <summary>
/// A call's token cap (null: none) and the parameter it is sent in (ADR-0020). Reasoning tokens count toward it in either.
/// <see cref="Repeated"/>: the call was refused the other parameter already, so a second refusal is final.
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
    /// where a server leaves those out, in words ("Unsupported parameter: 'max_tokens' …", "max_tokens is not supported"). A 400 about the cap's value
    /// ("max_tokens is too large"), about another parameter, or about anything else is not.
    /// </summary>
    internal bool IsRefusedBy(LlmException failure)
    {
        if (Tokens is null || Repeated || failure is not { Code: LlmErrors.HttpError, Status: 400 or 422 })
        {
            return false;
        }
        var name = Parameter == TokenCapParameter.MaxTokens ? "max_tokens" : "max_completion_tokens";
        if (failure.ProviderParameter is { } parameter)
        {
            return parameter == name && (failure.ProviderCode == UnsupportedParameter || Names(failure.Message, name));
        }
        return Names(failure.Message, name);
    }

    private static bool Names(string message, string parameter) => Refusal().Match(message) is { Success: true } refusal && refusal.Groups["name"].Value == parameter;

    /// <summary>A server's words for "this parameter is not supported"; the first parameter so named is the refused one, a second its replacement.</summary>
    [GeneratedRegex(
        """(unsupported|unknown|unrecognized)( request)? (parameter|argument|field)( supplied)?:? ?[`'"]?(?<name>max_(completion_)?tokens)\b|\b(?<name>max_(completion_)?tokens)[`'"]?( parameter)? is (not supported|unsupported)""",
        RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex Refusal();
}
