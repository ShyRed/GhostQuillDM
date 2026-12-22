using System.Text.Json;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// The secret guard alone (#68, ADR-0023, <see cref="SecretGuard"/>): what it withholds, the ordinary sentences it must leave, and when a secret of an
/// earlier round is out. The whole path is in <see cref="ArchivistSecretTests"/>.
/// </summary>
public sealed class SecretGuardTests
{
    private static ArchivistFact Secret(string text, params string[] entities) => new(text, 8, "dm_only", [.. entities]);

    private static ArchivistReply Reply(string summary, params ArchivistFact[] facts) => new(summary, 5, [.. facts], [], [], [], [], [], false);

    private static EntityCard Card(long id, string name, string description = "", string visibility = "public", params CardNote[] notes) =>
        new(id, 0, "archivist", null, name, "npc", [], description, visibility, "active", [], notes);

    private static ArchivistInput Input(int round, string language, string narration, IReadOnlyList<EntityCard>? cards = null, params EarlierText[] earlier) =>
        new(1, round, language, 1, 16384, ["Mira Ashdown"], [new RevealedAction(1, "Mira Ashdown", false, "I look around.")], [], narration, [], cards ?? [],
            ["Mira Ashdown"], ["Mira Ashdown"], null, [])
        { Earlier = earlier };

    private static readonly ArchivistFact English = Secret("Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Marta Venn", "Lantern of Vell");
    private static readonly ArchivistFact German = Secret("Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne.", "Marta Venn", "Laterne von Vell");

    private static IReadOnlyList<EntityCard> Cards(string language) => [Card(1, "Marta Venn"), Card(2, language == "de" ? "Laterne von Vell" : "Lantern of Vell")];

    private static string SummaryOf(string language, string sentence, int round = 4, string narration = "Quiet.", params EarlierText[] earlier) =>
        SecretGuard.Apply(Reply(sentence, language == "de" ? German : English), Input(round, language, narration, Cards(language), earlier)).Reply.RoundSummary;

    [Theory]
    [InlineData("en", "Marta pours the ale.")]
    [InlineData("en", "The Lantern is still missing.")]
    [InlineData("en", "Marta Venn says that the Lantern of Vell is held by the Fog Cult, and that Captain Raven vanished three years ago.")]
    [InlineData("en", "Mira hides a brass key under the third step.")]
    [InlineData("en", "Mira asks Marta Venn where the Lantern of Vell is hidden.")]
    [InlineData("en", "Marta, the innkeeper, says the party will find the Lantern at the inn.")]
    [InlineData("de", "Marta schenkt das Bier aus.")]
    [InlineData("de", "Die Laterne bleibt verschwunden.")]
    [InlineData("de", "Marta Venn sagt, dass die Laterne von Vell seit drei Jahren in den Händen der Gilde ist.")]
    [InlineData("de", "Mira fragt Marta Venn, wo die Laterne von Vell versteckt ist.")]
    public void A_sentence_that_only_names_the_same_people_stays(string language, string sentence)
    {
        Assert.Equal(sentence, SummaryOf(language, sentence));
    }

    [Theory]
    [InlineData("en", "The Lantern lies in the cistern.")]
    [InlineData("en", "It was stolen and lies in the old cistern.")]
    [InlineData("en", "MARTA has stolen it.")]
    [InlineData("de", "Die Laterne liegt in der Kelderzisterne.")]
    [InlineData("de", "Marta stahl sie.")]
    public void A_sentence_that_repeats_the_secret_in_other_words_is_withheld(string language, string sentence)
    {
        Assert.Equal("", SummaryOf(language, sentence));
        Assert.Equal("Mira rests.", SummaryOf(language, $"{sentence} Mira rests."));
    }

    [Fact]
    public void A_sentence_going_on_about_a_withheld_one_without_a_name_is_withheld_too()
    {
        Assert.Equal("Mira rests. The fog rolls in. Marta sings.",
            SummaryOf("en", "Mira rests. The fog rolls in. Marta stole the Lantern. She laughs about it. Marta sings."));
    }

    [Theory]
    [InlineData("en", "Marta Venn stole the Lantern of Vell.")]
    [InlineData("de", "Marta Venn stahl die Laterne von Vell.")]
    public void A_secret_of_an_earlier_round_is_out_once_the_narration_or_public_memory_tells_it(string language, string sentence)
    {
        var secret = language == "de" ? German : English;
        var planted = new EarlierText(2, secret.Text, true, secret.Entities);
        var found = language == "de" ? "In der Zisterne steht Marta mit der Laterne." : "In the cistern stands Marta with the Lantern.";

        // Nothing of it in the narration: the Archivist tells it from memory.
        Assert.Equal("", SummaryOf(language, sentence, earlier: planted));
        // A sentence of the narration tells it (also in an aside the characters do not see: the rule cannot tell the two apart).
        Assert.Equal(sentence, SummaryOf(language, sentence, narration: found, earlier: planted));
        Assert.Equal(sentence, SummaryOf(language, sentence, narration: $"({found})", earlier: planted));
        // Public memory of a round after it told it.
        Assert.Equal(sentence, SummaryOf(language, sentence, earlier: [planted, new EarlierText(3, sentence, false, [])]));
        // The same narration in the round that plants the secret: guarded.
        Assert.Equal("", SummaryOf(language, sentence, narration: found));
    }

    [Fact]
    public void A_new_secret_about_the_same_person_is_guarded_though_an_older_one_is_out()
    {
        var input = Input(5, "en", "(Unseen, Marta Venn poisons the wine in the cistern.)", Cards("en"), new EarlierText(2, English.Text, true, English.Entities));
        var guarded = SecretGuard.Apply(Reply("Marta Venn poisons the wine.", Secret("Marta Venn poisons the wine in the cistern.", "Marta Venn")), input);
        Assert.Equal("", guarded.Reply.RoundSummary);
        Assert.Equal(["summary_secret"], guarded.Withheld);
    }

    [Fact]
    public void What_a_players_action_says_is_public()
    {
        var input = Input(4, "en", "She is silent.", Cards("en")) with
        {
            Actions = [new RevealedAction(1, "Mira Ashdown", false, "I accuse Marta Venn: she has stolen the Lantern!")],
        };
        const string summary = "Mira accuses Marta Venn of having stolen the Lantern. Marta hid it in the cistern.";
        Assert.Equal("Mira accuses Marta Venn of having stolen the Lantern.", SecretGuard.Apply(Reply(summary, English), input).Reply.RoundSummary);
    }

    [Fact]
    public void A_reply_without_secrets_is_left_as_it_is()
    {
        var reply = Reply("Marta stole the Lantern.");
        var guarded = SecretGuard.Apply(reply, Input(4, "en", "Marta stole the Lantern.", Cards("en")));
        Assert.Same(reply, guarded.Reply);
        Assert.Empty(guarded.Withheld);
    }

    [Theory]
    [InlineData("One. Two! Three?", new[] { "One. ", "Two! ", "Three?" })]
    [InlineData("„Nein.“ Sie geht.\nEr bleibt…", new[] { "„Nein.“ ", "Sie geht.\n", "Er bleibt…" })]
    [InlineData("Am 3. Tag kam St. Elmo. Ende", new[] { "Am 3. Tag kam St. Elmo. ", "Ende" })]
    [InlineData("Version 1.5 is out", new[] { "Version 1.5 is out" })]
    [InlineData("", new string[0])]
    public void A_text_is_split_into_sentences_that_join_to_it_again(string text, string[] sentences)
    {
        Assert.Equal(sentences, SecretText.Sentences(text));
        Assert.Equal(text, string.Concat(SecretText.Sentences(text)));
    }

    [Theory]
    [InlineData("stole", "Stolen", true)]
    [InlineData("Zisterne", "Kelderzisterne", false)]
    [InlineData("vergiftet", "vergiftete", true)]
    [InlineData("secretly", "secretive", false)]
    [InlineData("Marta", "Martin", false)]
    [InlineData("stahl", "gestohlen", true)]
    [InlineData("stole", "gestohlen", true)]
    [InlineData("getötet", "tötete", true)]
    [InlineData("verriet", "verrät", true)]
    [InlineData("angezündet", "anzündete", true)]
    [InlineData("vergrub", "vergraben", true)]
    [InlineData("belügt", "gelogen", true)]
    [InlineData("tot", "tote", true)]
    [InlineData("tot", "total", false)]
    [InlineData("son", "song", false)]
    public void Words_are_the_same_in_inflected_forms_and_compounds_only(string a, string b, bool same)
    {
        Assert.Equal(same, SecretText.SameWord(a, b));
        Assert.Equal(same, SecretText.SameWord(b, a));
    }

    [Theory]
    [InlineData("Zisterne", "Kelderzisterne", true)]
    [InlineData("Sterne", "Kelderzisterne", false)]
    [InlineData("Laterne", "Zisterne", false)]
    public void A_longer_word_is_found_in_a_compound(string a, string b, bool found)
    {
        Assert.Equal(found, SecretText.Compound(a, b));
        Assert.Equal(found, SecretText.Compound(b, a));
    }

    /// <summary>The players know that the Lantern was stolen; who stole it is the secret, though each of its words is public.</summary>
    [Theory]
    [InlineData("en", "Marta reveals that she stole the Lantern herself.", "The Lantern was stolen. Marta serves the ale. Mira asks Marta about the Lantern.",
        "Marta Venn stole the Lantern of Vell.", "A relic, stolen years ago.", "Marta mourns the stolen Lantern.")]
    [InlineData("de", "Marta verrät, dass sie die Laterne gestohlen hat.", "Die Laterne wurde gestohlen. Marta schenkt Bier aus. Mira fragt Marta nach der Laterne.",
        "Die Laterne von Vell wurde von Marta Venn gestohlen.", "Ein Relikt, das gestohlen wurde.", "Marta trauert um die gestohlene Laterne.")]
    public void A_secret_of_public_words_is_what_it_connects(string language, string told, string ordinary, string secret, string description, string connected)
    {
        var lantern = language == "de" ? "Laterne von Vell" : "Lantern of Vell";
        IReadOnlyList<EntityCard> cards = [Card(1, "Marta Venn"), Card(2, lantern, description)];
        var fact = Secret(secret, "Marta Venn", lantern);
        string Kept(int round, string narration, params EarlierText[] earlier) =>
            SecretGuard.Apply(Reply($"{ordinary} {told}", fact), Input(round, language, narration, cards,
                [new EarlierText(0, description, false, [], Card: true), .. earlier])).Reply.RoundSummary;

        Assert.Equal(ordinary, Kept(4, lantern));
        // A public sentence that connected them before by chance told nothing.
        Assert.Equal(ordinary, Kept(4, lantern, new EarlierText(2, connected, false, [])));
        // Kept in a later round whose record names both and the theft apart, and out once a sentence of it says so.
        var planted = new EarlierText(4, secret, true, fact.Entities);
        Assert.Equal(ordinary, Kept(5, ordinary, planted));
        Assert.Equal($"{ordinary} {told}", Kept(5, told, planted));
    }

    [Fact]
    public void A_card_update_without_a_visibility_still_has_the_replys_shape_but_the_schema_requires_it()
    {
        using var reply = JsonDocument.Parse(
            """
            {"round_summary":"x","summary_importance":1,"facts":[],"thread_changes":[],"new_cards":[],
             "card_updates":[{"card":"Marta","field":"kind","value":"npc"}],"card_notes":[],"retired_cards":[],"scene_ended":false}
            """);
        Assert.Null(ArchivistSchema.Shape.Validate(reply.RootElement));
        Assert.Contains("\"required\":[\"card\",\"field\",\"value\",\"visibility\"]", ArchivistSchema.Schema.ToJson(), StringComparison.Ordinal);
        // Any other property may not be left out.
        using var without = JsonDocument.Parse(reply.RootElement.GetRawText().Replace("\"value\":\"npc\"", "\"visibility\":\"public\"", StringComparison.Ordinal));
        Assert.Equal("$.card_updates[0]: missing property \"value\".", ArchivistSchema.Shape.Validate(without.RootElement));
    }
}
