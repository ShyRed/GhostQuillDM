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
    [InlineData("empty_reply_cut_off")]
    [InlineData("character_dead")]
    [InlineData("no_check")]
    [InlineData("already_rolled")]
    [InlineData("invalid_turn_deadline")]
    [InlineData("invalid_mechanical_tag")]
    [InlineData("mechanics_unreadable")]
    [InlineData("character_down")]
    [InlineData("character_name_reserved")]
    [InlineData("character_name_taken")]
    [InlineData("dm_turn_running")]
    [InlineData("attribute_name_reserved")]
    [InlineData("settings_changed")]
    [InlineData("context_overflow")]
    [InlineData("invalid_json_reply")]
    [InlineData("reply_cut_off")]
    [InlineData("invalid_call_log_retention")]
    [InlineData("invalid_schema")]
    [InlineData("invalid_chapter_fallback_rounds")]
    [InlineData("job_not_failed")]
    [InlineData("hook_not_registered")]
    [InlineData("invalid_max_players_ceiling")]
    [InlineData("host_cannot_leave")]
    [InlineData("cannot_kick_host")]
    [InlineData("join_blocked")]
    [InlineData("invalid_character_status")]
    [InlineData("not_departed")]
    [InlineData("departure_settled")]
    [InlineData("character_not_down")]
    [InlineData("confirmation_required")]
    [InlineData("invalid_card_name")]
    [InlineData("invalid_card_kind")]
    [InlineData("invalid_visibility")]
    [InlineData("invalid_card_status")]
    [InlineData("card_description_too_long")]
    [InlineData("invalid_card_alias")]
    [InlineData("card_name_of_character")]
    [InlineData("card_name_taken")]
    [InlineData("invalid_note")]
    [InlineData("invalid_chapter_summary")]
    [InlineData("invalid_synopsis")]
    [InlineData("no_synopsis")]
    [InlineData("invalid_embeddings")]
    [InlineData("embedding_dimension_mismatch")]
    [InlineData("embedding_model_substituted")]
    [InlineData("embeddings_not_configured")]
    public async Task The_error_codes_of_the_player_phase_have_a_text(string code)
    {
        var english = (await _app.Browser().GetFromJsonAsync<Dictionary<string, string>>("/i18n/en.json"))!;

        Assert.True(english.ContainsKey($"error.{code}"), code);
    }

    [Fact]
    public async Task Every_key_the_scripts_name_literally_has_a_text()
    {
        var english = (await _app.Browser().GetFromJsonAsync<Dictionary<string, string>>("/i18n/en.json"))!;
        var scripts = Path.Join(WwwRoot(), "js");

        var missing = Directory.EnumerateFiles(scripts, "*.js", SearchOption.AllDirectories)
            .SelectMany(file => LiteralKey().Matches(File.ReadAllText(file)).Select(m => $"{Path.GetFileName(file)}: {m.Groups[1].Value}"))
            .Where(found => !english.ContainsKey(found[(found.IndexOf(": ", StringComparison.Ordinal) + 2)..]))
            .Distinct()
            .ToList();

        Assert.Empty(missing);
    }

    /// <summary>The source folder of the embedded web UI.</summary>
    private static string WwwRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Join(dir.FullName, "src", "GhostQuillDM", "wwwroot");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new DirectoryNotFoundException("src/GhostQuillDM/wwwroot not found above the test output.");
    }

    [GeneratedRegex(@"\{[A-Za-z]+\}")]
    private static partial Regex Placeholder();

    /// <summary>A translation looked up with a literal key: <c>t('story.retry')</c>.</summary>
    [GeneratedRegex(@"\bt\('([A-Za-z0-9_.]+)'")]
    private static partial Regex LiteralKey();
}
