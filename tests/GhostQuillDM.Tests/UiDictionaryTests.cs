using System.Net.Http.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>The embedded UI's dictionaries (spec §8, ADR-0009): every UI language has the same keys, and every error code has a text.</summary>
public sealed partial class UiDictionaryTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task German_and_english_have_the_same_keys_and_no_empty_text()
    {
        var client = _app.Browser();

        var english = (await client.GetFromJsonAsync<Dictionary<string, string>>("/i18n/en.json"))!;
        var german = (await client.GetFromJsonAsync<Dictionary<string, string>>("/i18n/de.json"))!;

        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), german.Keys.Order(StringComparer.Ordinal));
        Assert.All(english.Concat(german), pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key));
        // Placeholders such as {name} match between the languages.
        Assert.All(english, pair => Assert.Equal(
            Placeholder().Matches(pair.Value).Select(m => m.Value).Order(StringComparer.Ordinal),
            Placeholder().Matches(german[pair.Key]).Select(m => m.Value).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("no_character")]
    [InlineData("invalid_action")]
    [InlineData("action_too_long")]
    [InlineData("dm_turn_started")]
    [InlineData("invalid_round")]
    [InlineData("invalid_action_max_length")]
    [InlineData("condensed_too_long")]
    [InlineData("action_not_condensed")]
    [InlineData("dm_turn_not_started")]
    [InlineData("condensed_reply_too_long")]
    [InlineData("condensed_reply_cut_off")]
    [InlineData("action_too_long_to_condense")]
    [InlineData("dm_turn_final")]
    [InlineData("dm_turn_regenerating")]
    [InlineData("invalid_dm_turn")]
    [InlineData("dm_turn_too_long")]
    [InlineData("dm_turn_changed")]
    [InlineData("invalid_attempt")]
    public async Task The_error_codes_of_the_player_phase_have_a_text(string code)
    {
        var english = (await _app.Browser().GetFromJsonAsync<Dictionary<string, string>>("/i18n/en.json"))!;

        Assert.True(english.ContainsKey($"error.{code}"), code);
    }

    [GeneratedRegex(@"\{[A-Za-z]+\}")]
    private static partial Regex Placeholder();
}
