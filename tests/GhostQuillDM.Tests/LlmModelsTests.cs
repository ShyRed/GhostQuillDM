using GhostQuillDM.Llm;

namespace GhostQuillDM.Tests;

/// <summary>When the model a response names counts as the one requested, and when as a substitution (#16, ADR-0020).</summary>
public sealed class LlmModelsTests
{
    [Theory]
    [InlineData("granite-4.1-8b", "granite-4.1-8b")]
    [InlineData("Granite-4.1-8B", "granite-4.1-8b")]
    [InlineData("granite-4.1-8b", "ibm/granite-4.1-8b")]
    [InlineData("ibm/granite-4.1-8b", "granite-4.1-8b")]
    [InlineData("Qwen/Qwen3-8B", "qwen3-8b")]
    [InlineData("qwen3", "qwen3:latest")]
    [InlineData("gpt-4o", "gpt-4o-2024-08-06")]
    [InlineData("claude-x", "claude-x-20250101")]
    [InlineData("gpt-4", "gpt-4-0613")]
    public void The_same_model_under_another_spelling_is_no_substitution(string requested, string answered) =>
        Assert.True(LlmModels.Same(requested, answered));

    [Theory]
    [InlineData("llama3", "llama3-70b")]
    [InlineData("qwen3", "qwen3-235b-a22b")]
    [InlineData("qwen3", "qwen3:8b")]
    [InlineData("gpt-4o", "gpt-4o-mini")]
    [InlineData("no-such-model", "ibm/granite-4.1-8b")]
    [InlineData("gpt-4", "gpt-4-12345")]
    public void Another_model_is_a_substitution(string requested, string answered) =>
        Assert.False(LlmModels.Same(requested, answered));
}
