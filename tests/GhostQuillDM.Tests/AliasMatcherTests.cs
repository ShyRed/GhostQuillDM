using GhostQuillDM.Memory;

namespace GhostQuillDM.Tests;

/// <summary>
/// The alias trigger (#18, spec §6, ADR-0009, ADR-0023): an entity card is mentioned where its name or an alias appears as a whole word,
/// compared ordinal ignore-case, which folds umlauts but never treats ß and SS as equal. #19 reuses it to put cards into the DM's prompt.
/// </summary>
public sealed class AliasMatcherTests
{
    [Theory]
    [InlineData("Jörg", "JÖRG wartet am Tor.")]
    [InlineData("JÖRG", "Da ist jörg.")]
    [InlineData("Ärger", "Sie suchen ÄRGER, sagt er.")]
    [InlineData("Übel", "das übel naht")]
    [InlineData("Old Mara", "They meet OLD MARA at dawn.")]
    [InlineData("Old Mara", "They meet old\n  Mara at dawn.")]
    [InlineData("Jörg", "\"Jörg!\" ruft sie.")]
    [InlineData("Jörg", "(Jörg)")]
    [InlineData("Jörg", "Jörg's sword")]
    [InlineData("Jörg", "Jörg, Mira und Corin")]
    [InlineData("Jörg", "Jörg")]
    [InlineData("Eldmoor", "die Eldmoor-Brücke")]
    [InlineData("Dr. Voss", "Ask Dr. Voss.")]
    [InlineData("STRAßE", "die straße")]
    public void A_name_or_alias_matches_as_a_whole_word_ignoring_case_including_umlauts(string term, string text)
    {
        Assert.True(AliasMatcher.Mentions(text, term));
    }

    [Theory]
    // Whole words only: a name inside a longer word is no mention (Kobold Lite added whole-word matching because substrings misfire).
    [InlineData("Jörg", "Jörgensen kommt.")]
    [InlineData("Mara", "Tamara sings.")]
    [InlineData("Rat", "Der Rathaus-Platz")]
    [InlineData("Old Mara", "Old Maradon")]
    // German compounds and inflected forms are whole words of their own: list them as aliases when they matter (ADR-0023).
    [InlineData("Höhle", "die Drachenhöhle")]
    [InlineData("Jörg", "Jörgs Schwert")]
    [InlineData("Jörg", "Jörg\u0308x")]
    // Ordinal ignore-case does not treat ß and SS as equal (ADR-0009): list both spellings when it matters.
    [InlineData("Straße", "die STRASSE")]
    [InlineData("STRASSE", "die Straße")]
    [InlineData("Jörg", "Jorg")]
    [InlineData("", "anything")]
    [InlineData("  ", "anything")]
    public void A_name_inside_another_word_or_spelled_otherwise_is_no_mention(string term, string text)
    {
        Assert.False(AliasMatcher.Mentions(text, term));
    }

    [Fact]
    public void A_second_occurrence_counts_when_the_first_is_inside_a_word()
    {
        Assert.True(AliasMatcher.Mentions("Jörgensen and Jörg", "jörg"));
    }

    [Fact]
    public void Cards_are_found_by_any_of_their_terms_in_the_order_of_their_first_mention()
    {
        var matcher = new AliasMatcher([(1, ["Jörg", "the innkeeper"]), (2, ["Eldmoor"]), (3, ["the Red Hand", "Rote Hand"]), (4, ["Mira"])]);

        var found = matcher.Find("In Eldmoor, THE INNKEEPER fears the rote hand. Eldmoor sleeps.");

        Assert.Equal([2L, 1L, 3L], found);
        Assert.Empty(matcher.Find("Nothing here, Tamara."));
    }

    [Theory]
    [InlineData("Jörg", "JÖRG")]
    [InlineData("Old  Mara", " old mara ")]
    [InlineData("the Red Hand", "THE RED HAND")]
    public void A_card_is_named_by_its_name_or_alias_ignoring_case_and_spacing(string a, string b)
    {
        Assert.True(AliasMatcher.SameName(a, b));
    }

    [Theory]
    [InlineData("Straße", "STRASSE")]
    [InlineData("Jörg", "Jörgs")]
    [InlineData("Jörg", "Jorg")]
    public void Names_that_differ_in_letters_are_different_names(string a, string b)
    {
        Assert.False(AliasMatcher.SameName(a, b));
    }

    [Theory]
    [InlineData("Jo\u0308rg", "Jörg")]
    [InlineData("Mi\u00ADra", "Mira")]
    [InlineData("Mi\u200Bra", "Mira")]
    [InlineData("\u200E Old\u00A0\u00A0Mara \n", "Old Mara")]
    public void Story_names_are_nfc_without_format_characters_and_single_spaced(string raw, string normalized)
    {
        Assert.Equal(normalized, StoryNames.Normalize(raw));
        Assert.True(StoryNames.Same(raw, normalized.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("Jörg", "Da kommt Jo\u0308rg.")]
    [InlineData("Mira", "Then Mi\u00ADra waits.")]
    [InlineData("Mira", "Then Mi\u200Bra waits.")]
    [InlineData("Jo\u0308rg", "JÖRG!")]
    public void Decomposed_letters_and_format_characters_never_hide_a_mention(string term, string text)
    {
        Assert.True(AliasMatcher.Mentions(text, term));
    }

    [Theory]
    [InlineData("\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645")]
    [InlineData("\u0915\u094D\u200D\u0937")]
    public void Zero_width_non_joiner_and_joiner_stay_as_they_spell_names(string name)
    {
        Assert.Equal(name, StoryNames.Normalize(name));
        Assert.False(StoryNames.Same(name, name.Replace("\u200C", "", StringComparison.Ordinal).Replace("\u200D", "", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_capital_sharp_s_is_not_folded()
    {
        Assert.False(StoryNames.Same("STRAẞE", "straße"));
        Assert.False(AliasMatcher.Mentions("die straße", "STRAẞE"));
    }
}
