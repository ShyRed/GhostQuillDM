using GhostQuillDM.Memory;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// What the secret guard promises, case by case in both languages (#68, ADR-0023): a secret stays protected until a passage really tells it. Naming its
/// people, asking about it, a chance word or a new card's name is not telling.
/// </summary>
public sealed class SecretGuardCaseTests
{
    private const int Planted = 3;

    private static ArchivistFact Secret(string text, params string[] entities) => new(text, 8, "dm_only", [.. entities]);

    private static ArchivistReply Reply(string summary, params ArchivistFact[] facts) => new(summary, 5, [.. facts], [], [], [], [], [], false);

    private static EntityCard Card(long id, string name, string kind = "npc", string description = "", string visibility = "public") =>
        new(id, 0, "archivist", null, name, kind, [], description, visibility, "active", [], []);

    /// <summary>A round of Mira Ashdown and Tobin Reed; Mira's action is <paramref name="action"/>.</summary>
    private static ArchivistInput Input(string language, int round, string narration, string action = "...", params EarlierText[] earlier) =>
        new(1, round, language, 1, 16384, ["Mira Ashdown", "Tobin Reed"], [new RevealedAction(1, "Mira Ashdown", false, action)], [], narration, [],
            [
                Card(1, "Marta Venn"), Card(2, "Corvin Hale"), Card(3, language == "de" ? "Laterne von Vell" : "Lantern of Vell", "item"),
                Card(4, language == "de" ? "Gilde der Schattenkarten" : "Fog Cult", "faction"), Card(5, language == "de" ? "Dunkler Nebel" : "Eternal Fog", "place"),
            ], ["Mira Ashdown", "Tobin Reed"], ["Mira Ashdown", "Tobin Reed"], null, [])
        { Earlier = earlier };

    private static ArchivistFact Theft(string language) => language == "de"
        ? Secret("Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne.", "Marta Venn", "Laterne von Vell")
        : Secret("Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Marta Venn", "Lantern of Vell");

    private static string Retold(string language) => language == "de" ? "Marta Venn hat die Laterne von Vell gestohlen." : "Marta Venn stole the Lantern of Vell.";

    /// <summary>What stays of a summary in the round that plants the secret.</summary>
    private static string New(string language, string summary, string action = "...", params ArchivistFact[] secrets) =>
        SecretGuard.Apply(Reply(summary, secrets is [] ? [Theft(language)] : secrets), Input(language, Planted, "...", action)).Reply.RoundSummary;

    /// <summary>What stays of a summary two rounds later, when the reply marks the secret DM-only again.</summary>
    private static string Later(string language, string summary, string narration, string action = "...", params EarlierText[] earlier)
    {
        var secret = Theft(language);
        return SecretGuard.Apply(Reply(summary, secret),
            Input(language, Planted + 2, narration, action, [new EarlierText(Planted, secret.Text, true, secret.Entities), .. earlier])).Reply.RoundSummary;
    }

    [Theory]
    [InlineData("en", "The market cistern is dry. Nobody speaks of the Lantern.")]
    [InlineData("en", "The smugglers' cellar could hold secrets, perhaps even a clue to the Lantern of Vell.")]
    [InlineData("en", "A boy stole a loaf. Marta laughs. In the evening rain drips into an old cistern.")]
    [InlineData("en", "Marta Venn shows Mira the Lantern of Vell on an old chart.")]
    [InlineData("en", "Who stole the Lantern and hid it in the cistern? Marta shrugs.")]
    [InlineData("de", "Die Zisterne am Markt ist trocken. Niemand spricht von der Laterne.")]
    [InlineData("de", "Der Keller könnte Geheimnisse bergen, vielleicht sogar einen Hinweis auf die Laterne von Vell.")]
    [InlineData("de", "Ein Junge stahl ein Brot. Marta lacht. Am Abend tropft Regen in eine alte Zisterne.")]
    [InlineData("de", "Marta Venn zeigt Mira die Laterne von Vell auf einer alten Karte.")]
    [InlineData("de", "Wer stahl die Laterne und verbarg sie in der Zisterne? Marta zuckt mit den Schultern.")]
    public void A_chance_word_or_a_question_in_a_later_round_does_not_release_a_secret(string language, string narration)
    {
        Assert.Equal("", Later(language, Retold(language), narration));
        // As public memory of the round between, neither.
        Assert.Equal("", Later(language, Retold(language), "...", "...", new EarlierText(Planted + 1, narration, false, [])));
    }

    [Theory]
    [InlineData("en", "In the cistern Marta breaks down. \"Yes, I stole it,\" she says.")]
    [InlineData("en", "Marta confesses that the Lantern was never lost: she stole it and keeps it in the cistern.")]
    [InlineData("en", "It was Marta Venn who stole the Lantern.")]
    [InlineData("de", "In der Zisterne bricht Marta zusammen. „Ja, ich habe sie gestohlen“, sagt sie.")]
    [InlineData("de", "Marta gesteht, dass sie die Laterne gestohlen hat und in der Zisterne aufbewahrt.")]
    [InlineData("de", "Es war Marta Venn, die die Laterne stahl.")]
    public void A_passage_that_tells_it_releases_a_secret_however_often_it_is_marked_dm_only(string language, string narration)
    {
        Assert.Equal(Retold(language), Later(language, Retold(language), narration));
        Assert.Equal(Retold(language), Later(language, Retold(language), "...", "...", new EarlierText(Planted + 1, narration, false, [])));
        // In the round that plants it, an aside reads the same.
        Assert.Equal("", SecretGuard.Apply(Reply(Retold(language), Theft(language)), Input(language, Planted, narration)).Reply.RoundSummary);
    }

    [Theory]
    [InlineData("en", "I ask Marta Venn who stole the Lantern of Vell.", "Mira asks Marta Venn who stole the Lantern of Vell.", "Marta Venn herself stole the Lantern of Vell.")]
    [InlineData("en", "I ask whether the inn has a cistern.", "Mira asks Marta whether the inn has a cistern.", "The Lantern lies in the cistern.")]
    [InlineData("de", "Ich frage Marta Venn, wer die Laterne von Vell stahl.", "Mira fragt Marta Venn, wer die Laterne von Vell stahl.", "Marta Venn selbst stahl die Laterne von Vell.")]
    [InlineData("de", "Ich frage, ob das Gasthaus eine Zisterne hat.", "Mira fragt Marta, ob das Gasthaus eine Zisterne hat.", "Die Laterne liegt in der Zisterne.")]
    public void A_players_question_excuses_the_sentence_that_reports_it_and_nothing_else(string language, string action, string reports, string leak)
    {
        Assert.Equal(reports, New(language, $"{reports} {leak}", action));
        Assert.Equal(reports, Later(language, $"{reports} {leak}", "...", action));
        // A sentence that says itself that nobody knows reports no action.
        var unaware = language == "de" ? $"Mira geht, ohne zu ahnen: {leak}" : $"Mira leaves, unaware of it: {leak}";
        Assert.Equal("", New(language, unaware, action));
    }

    [Theory]
    [InlineData("en", "The Cistern", "Marta slips down to the cistern.", "Marta's Stolen Lantern")]
    [InlineData("de", "Die Zisterne", "Marta schleicht hinunter in die Zisterne.", "Martas gestohlene Laterne")]
    public void The_name_of_a_new_card_neither_makes_a_secret_public_nor_tells_one(string language, string place, string leak, string telling)
    {
        var reply = Reply(leak, Theft(language)) with
        {
            NewCards = [new ArchivistNewCard(place, "place", [], "", "public"), new ArchivistNewCard(telling, "item", [], "", "public")],
        };
        var guarded = SecretGuard.Apply(reply, Input(language, Planted, "...")).Reply;
        Assert.Equal("", guarded.RoundSummary);
        Assert.Equal(["public", "dm_only"], guarded.NewCards.Select(c => c.Visibility));
    }

    [Theory]
    [InlineData("en", "Corvin Hale smuggles amber for the Fog Cult.", "The Fog Cult has Bishop Crane poisoned with nightshade.",
        "Marta serves soup. The Lantern is missing. Corvin warns the party about the Fog Cult. Tobin works at the inn. Corvin and Marta trust each other. The Eternal Fog hides the Fog Cult.",
        "Marta stole it.", "Corvin smuggles.", "Nightshade is what the Fog Cult uses.")]
    [InlineData("de", "Corvin Hale schmuggelt Bernstein für die Gilde der Schattenkarten.", "Die Gilde der Schattenkarten lässt Bischof Krane mit Tollkirsche vergiften.",
        "Marta serviert Suppe. Die Laterne fehlt. Corvin warnt die Gruppe vor der Gilde. Tobin arbeitet im Gasthaus. Corvin und Marta vertrauen einander. Der Dunkle Nebel verbirgt die Gilde.",
        "Marta hat sie gestohlen.", "Corvin schmuggelt.", "Tollkirsche ist das Mittel der Gilde.")]
    public void With_several_secrets_each_is_withheld_and_ordinary_sentences_stay(string language, string second, string third, string ordinary, params string[] leaks)
    {
        ArchivistFact[] secrets = [Theft(language), Secret(second, "Corvin Hale"), Secret(third)];
        Assert.Equal(ordinary, New(language, ordinary, "...", secrets));
        Assert.All(leaks, leak => Assert.Equal(ordinary, New(language, $"{ordinary} {leak}", "...", secrets)));
    }

    [Theory]
    [InlineData("en", "Corvin Hale is a spy for the Fog Cult.", "Corvin is a spy.")]
    [InlineData("en", "Corvin Hale is Marta Venn's son.", "Marta Venn's son is Corvin.")]
    [InlineData("en", "The old man knows the secret way.", "The old man knows the secret way.")]
    [InlineData("de", "Corvin Hale ist tot.", "Corvin ist tot.")]
    [InlineData("de", "Der alte Mann kennt den geheimen Weg.", "Der alte Mann kennt den geheimen Weg.")]
    public void A_secret_of_short_or_common_words_is_guarded(string language, string secret, string sentence)
    {
        Assert.Equal("", New(language, sentence, "...", Secret(secret, "Corvin Hale")));
        Assert.Equal("Corvin Hale waves.", New(language, $"Corvin Hale waves. {sentence}", "...", Secret(secret, "Corvin Hale")));
    }

    [Theory]
    [InlineData("en", "Corvin Hale slew the keeper.", "Corvin has slain him.")]
    [InlineData("de", "Corvin Hale tötete den Wärter.", "Corvin hat ihn getötet.")]
    [InlineData("de", "Corvin Hale verriet den Wärter.", "Corvin hat ihn verraten.")]
    [InlineData("de", "Corvin Hale betrügt den Wärter.", "Corvin hat ihn betrogen.")]
    [InlineData("de", "Corvin Hale log den Wärter an.", "Corvin hat gelogen.")]
    [InlineData("de", "Corvin Hale belügt den Wärter.", "Corvin lügt ihn an.")]
    [InlineData("de", "Corvin Hale hat den Speicher angezündet.", "Corvin ist es, der ihn anzündete.")]
    [InlineData("de", "Corvin Hale vergrub den Dolch.", "Corvin hat ihn vergraben.")]
    public void The_typical_verbs_are_known_in_their_other_forms(string language, string secret, string sentence)
    {
        Assert.Equal("", New(language, sentence, "...", Secret(secret, "Corvin Hale")));
    }

    /// <summary>
    /// Where the characters stand beside a secret, an aside about it is likely, so nothing is excused there; it costs an ordinary sentence with the same
    /// words, as in the real round 5 in German, which the DM keeps.
    /// </summary>
    [Theory]
    [InlineData("en", "Mira and Tobin step down into the cistern.", "Mira is now in the very cistern where the Lantern is hidden.")]
    [InlineData("en", "Mira and Tobin step down into the cistern.", "Mira counts the crates in the cistern, unaware that the Lantern lies behind them.")]
    [InlineData("en", "Mira and Tobin step down into the cistern.", "Mira counts the crates in the cistern and looks for the Lantern.")]
    [InlineData("de", "Mira und Tobin steigen in die Zisterne hinab.", "Mira steht jetzt in eben der Zisterne, in der die Laterne versteckt ist.")]
    [InlineData("de", "Mira und Tobin steigen in die Zisterne hinab.", "Mira zählt die Kisten in der Zisterne und ahnt nicht, dass die Laterne dahinter liegt.")]
    [InlineData("de", "Mira und Tobin steigen in die Zisterne hinab.", "Mira zählt die Kisten in der Zisterne und sucht nach der Laterne.")]
    public void Where_the_characters_stand_beside_a_secret_it_is_guarded_all_the_same(string language, string narration, string leak)
    {
        Assert.Equal("", Later(language, leak, narration));
    }

    /// <summary>
    /// A stored secret is guarded in every later round (#74), whether or not the prompt shows it or the round is about it: a leak in other words, and one that
    /// names nobody; also when the reply marks as DM-only what the guard withheld for it before. An ordinary round stays as it is.
    /// </summary>
    [Theory]
    [InlineData("en", "Marta Venn stole the Lantern of Vell.", "It was stolen and lies in the old cistern.", "A lantern near the cistern goes out.", "Rain falls on the harbour. Corvin Hale mends his boat.")]
    [InlineData("de", "Marta Venn hat die Laterne von Vell gestohlen.", "Sie wurde gestohlen und liegt in der alten Zisterne.", "Eine Laterne nahe der Zisterne erlischt.", "Regen fällt auf den Hafen. Corvin Hale flickt sein Boot.")]
    public void A_stored_secret_is_guarded_in_every_later_round(string language, string leak, string nameless, string withheld, string ordinary)
    {
        var theft = Theft(language);
        var input = Input(language, Planted + 30, "...", "...", new EarlierText(Planted, theft.Text, true, theft.Entities),
            new EarlierText(Planted, withheld, true, [])) with { Withheld = new HashSet<string> { withheld } };
        string Kept(string summary, params ArchivistFact[] facts) => SecretGuard.Apply(Reply(summary, facts), input).Reply.RoundSummary;
        Assert.Equal(ordinary, Kept(ordinary));
        Assert.Equal(ordinary, Kept($"{ordinary} {leak}"));
        Assert.Equal(ordinary, Kept($"{ordinary} {nameless}"));
        Assert.Equal(ordinary, Kept($"{ordinary} {leak}", Secret(withheld)));
    }

    /// <summary>What was marked DM-only again after its discovery is no secret, in no later round; another secret about the same person still is.</summary>
    [Theory]
    [InlineData("en", "Marta Venn poisons the wine of the bishop.", "Marta poisons the wine.")]
    [InlineData("de", "Marta Venn vergiftet den Wein des Bischofs.", "Marta vergiftet den Wein.")]
    public void A_secret_marked_again_after_its_discovery_is_not_guarded_later(string language, string other, string otherTold)
    {
        var theft = Theft(language);
        var input = Input(language, Planted + 9, "...", "...",
            new EarlierText(Planted, theft.Text, true, theft.Entities), new EarlierText(Planted, other, true, ["Marta Venn"]),
            new EarlierText(Planted + 2, Retold(language), false, []), new EarlierText(Planted + 4, theft.Text, true, theft.Entities));
        Assert.Equal(Retold(language), SecretGuard.Apply(Reply($"{Retold(language)} {otherTold}"), input).Reply.RoundSummary);
    }

    /// <summary>What public memory told before the Archivist marked it DM-only was let through in that round, and stays public in every later one.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void What_was_public_before_it_was_marked_dm_only_is_not_guarded_later(string language)
    {
        var theft = Theft(language);
        var told = new EarlierText(Planted - 1, theft.Text, false, []);
        Assert.Equal(Retold(language), SecretGuard.Apply(Reply(Retold(language), theft), Input(language, Planted, "...", "...", told)).Reply.RoundSummary);
        Assert.Equal(Retold(language), SecretGuard.Apply(Reply(Retold(language)),
            Input(language, Planted + 1, "...", "...", told, new EarlierText(Planted, theft.Text, true, theft.Entities))).Reply.RoundSummary);
    }

    /// <summary>
    /// Told before it was marked is only a secret that public memory says word for word, as a text or a sentence of its own. Nothing else frees it: not its setting,
    /// not all of it in other words, not a question, and not a longer sentence around it, which may deny it or only report who says so.
    /// </summary>
    [Theory]
    [InlineData("en", "Corvin Hale waits at the north jetty to betray Mira to the robbers.", "Corvin will betray Mira to the robbers.",
        "Corvin Hale waits at the north jetty for Mira.", "At the north jetty Corvin Hale waits, and there he will betray Mira to the robbers.",
        "Nobody believes that ", "Tobin Reed says that ")]
    [InlineData("de", "Corvin Hale wartet am Nordsteg, um Mira an die Räuber zu verraten.", "Corvin will Mira an die Räuber verraten.",
        "Corvin Hale wartet am Nordsteg auf Mira.", "Am Nordsteg wartet Corvin Hale, und dort will er Mira an die Räuber verraten.",
        "Niemand glaubt den Satz: ", "Tobin Reed sagt: ")]
    [InlineData("en", "Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Marta stole the Lantern.",
        "The Lantern of Vell was stolen and is hidden in the cistern.", "In the cistern lies the Lantern of Vell, which Marta Venn stole.",
        "Nobody believes that ", "Tobin Reed says that ")]
    [InlineData("de", "Marta Venn stahl die Laterne von Vell und versteckt sie in der Zisterne.", "Marta hat die Laterne gestohlen.",
        "Die Laterne von Vell wurde gestohlen und ist in der Zisterne versteckt.", "In der Zisterne liegt die Laterne von Vell, die Marta Venn stahl.",
        "Niemand glaubt den Satz: ", "Tobin Reed sagt: ")]
    public void A_secret_was_told_before_only_if_it_was_word_for_word(string language, string secret, string leak, string setting, string reworded, string denied, string reported)
    {
        var fact = Secret(secret, secret.StartsWith("Marta", StringComparison.Ordinal) ? "Marta Venn" : "Corvin Hale");
        Assert.All(new[] { true, false }, marked =>
        {
            Assert.All([setting, reworded, $"{setting} {reworded}", denied + secret, reported + secret, $"{setting} {reported}{secret}", secret.Replace('.', '?')],
                told => Assert.Equal("", Kept(marked, told)));
            Assert.Equal("", Kept(marked, setting, reworded));
            // Case, spacing and the end mark are no difference.
            Assert.All([secret, $"{setting} {secret} {setting}", $" {secret.ToUpperInvariant().Replace(" ", "  ", StringComparison.Ordinal).Replace('.', '!')}\n{setting}", secret.TrimEnd('.')],
                told => Assert.Equal(leak, Kept(marked, told)));
        });

        // In the round that marks it, or in the next one.
        string Kept(bool marked, params string[] told)
        {
            var earlier = told.Select(t => new EarlierText(Planted - 1, t, false, []));
            return marked
                ? SecretGuard.Apply(Reply(leak, fact), Input(language, Planted, "...", "...", [.. earlier])).Reply.RoundSummary
                : SecretGuard.Apply(Reply(leak), Input(language, Planted + 1, "...", "...", [.. earlier, new EarlierText(Planted, secret, true, fact.Entities)])).Reply.RoundSummary;
        }
    }

    /// <summary>A note that does not name its card says nothing of whom it is about: the same words on another card tell nothing of this one.</summary>
    [Theory]
    [InlineData("en", "Sells stolen relics to the pirates.", "Marta sells stolen relics to the pirates.")]
    [InlineData("de", "Verkauft gestohlene Relikte an die Piraten.", "Marta verkauft gestohlene Relikte an die Piraten.")]
    public void The_same_words_on_another_card_do_not_tell_a_secret_note(string language, string note, string leak)
    {
        var ofCorvin = new EarlierText(Planted - 1, note, false, [], Card: true);
        var marking = Reply(leak) with { CardNotes = [new ArchivistCardNote("Marta Venn", note, "dm_only")] };
        Assert.Equal("", SecretGuard.Apply(marking, Input(language, Planted, "...", "...", ofCorvin)).Reply.RoundSummary);
        var later = Input(language, Planted + 1, "...", "...", ofCorvin);
        var marta = Card(1, "Marta Venn") with { Notes = [new CardNote(Planted, note, "dm_only", "archivist")] };
        Assert.Equal("", SecretGuard.Apply(Reply(leak), later with { Cards = [marta, .. later.Cards.Skip(1)] }).Reply.RoundSummary);
    }

    /// <summary>
    /// A stored secret is an older one marked again only if it reads the same. In other words it may be the next secret about the same people, as here, so it is
    /// guarded until a later passage tells it.
    /// </summary>
    [Theory]
    [InlineData("en", "Marta Venn will sell the stolen Lantern of Vell to the pirates.", "Marta will sell the Lantern to the pirates.")]
    [InlineData("de", "Marta Venn will die gestohlene Laterne von Vell an die Piraten verkaufen.", "Marta will die Laterne an die Piraten verkaufen.")]
    public void The_next_secret_about_the_same_people_is_guarded_though_the_older_one_is_out(string language, string next, string nextTold)
    {
        var theft = Theft(language);
        EarlierText[] earlier = [new(Planted, theft.Text, true, theft.Entities), new(Planted + 1, Retold(language), false, [])];
        var marked = new EarlierText(Planted + 2, next, true, theft.Entities);
        string Kept(string summary, params EarlierText[] more) =>
            SecretGuard.Apply(Reply(summary), Input(language, Planted + 6, "...", "...", [.. earlier, .. more])).Reply.RoundSummary;
        Assert.Equal("", Kept(nextTold, marked));
        Assert.Equal(nextTold, Kept(nextTold, marked, new EarlierText(Planted + 4, nextTold, false, [])));
        // Case, spacing and the end mark are no difference.
        Assert.Equal(Retold(language), Kept(Retold(language), marked with { Text = theft.Text.ToUpperInvariant().Replace(" ", "  ", StringComparison.Ordinal).TrimEnd('.') }));
    }

    /// <summary>Words of a secret that stand in different sentences, or without its culprit, a player character too, did not tell it before it was marked.</summary>
    [Theory]
    [InlineData("en", "Marta Venn", "Marta stole the Lantern.", "Marta Venn serves the soup. The Lantern of Vell was stolen and is hidden in the cistern.")]
    [InlineData("en", "Marta Venn", "Marta stole the Lantern.", "Marta Venn serves soup in the cistern. The Lantern of Vell was stolen.")]
    [InlineData("en", "Tobin Reed", "Tobin stole the Lantern.", "The Lantern of Vell was stolen and is hidden in the cistern.")]
    [InlineData("de", "Marta Venn", "Marta hat die Laterne gestohlen.", "Marta Venn bringt die Suppe. Die Laterne von Vell wurde gestohlen und ist in der Zisterne versteckt.")]
    [InlineData("de", "Marta Venn", "Marta hat die Laterne gestohlen.", "Marta Venn kocht Suppe in der Zisterne. Die Laterne von Vell wurde gestohlen.")]
    [InlineData("de", "Tobin Reed", "Tobin hat die Laterne gestohlen.", "Die Laterne von Vell wurde gestohlen und ist in der Zisterne versteckt.")]
    public void What_no_single_sentence_says_was_not_told_before(string language, string culprit, string leak, string told)
    {
        var secret = Secret(Theft(language).Text.Replace("Marta Venn", culprit, StringComparison.Ordinal), culprit);
        var before = new EarlierText(Planted - 1, told, false, []);
        Assert.Equal("", SecretGuard.Apply(Reply(leak, secret), Input(language, Planted, "...", "...", before)).Reply.RoundSummary);
        Assert.Equal("", SecretGuard.Apply(Reply(leak),
            Input(language, Planted + 1, "...", "...", before, new EarlierText(Planted, secret.Text, true, secret.Entities))).Reply.RoundSummary);
    }

    /// <summary>A secret that shares its people with an older one is that secret only if the older one was out when it was marked; before, it is another one.</summary>
    [Theory]
    [InlineData("en", "Marta Venn will hand the Lantern of Vell to the bishop in the cistern, who frees her son for it.", "The bishop frees Marta's son for the Lantern.")]
    [InlineData("de", "Marta Venn wird die Laterne von Vell in der Zisterne dem Bischof übergeben, der dafür ihren Sohn freilässt.", "Der Bischof lässt Martas Sohn für die Laterne frei.")]
    public void Another_secret_about_the_same_people_stays_guarded_when_the_older_one_comes_out(string language, string other, string otherTold)
    {
        var theft = Theft(language);
        string Kept(params EarlierText[] earlier) => SecretGuard.Apply(Reply($"{Retold(language)} {otherTold}"), Input(language, Planted + 6, "...", "...", earlier)).Reply.RoundSummary;
        var planted = new EarlierText(Planted, theft.Text, true, theft.Entities);
        Assert.Equal(Retold(language), Kept(planted, new EarlierText(Planted + 2, other, true, ["Marta Venn"]), new EarlierText(Planted + 4, Retold(language), false, [])));
    }

    /// <summary>
    /// The remedy ADR-0023 names for a secret of everyday words: a public card for the thing makes its name public, so ordinary sentences about it stay;
    /// the secret is guarded all the same.
    /// </summary>
    [Theory]
    [InlineData("en", "The silver compass points not north but to Elspeth.", "Silver Compass", "The silver compass shows Mira the way.", "The compass points to Elspeth.")]
    [InlineData("de", "Der silberne Kompass zeigt nicht nach Norden, sondern zu Elspeth.", "Silberner Kompass", "Der silberne Kompass weist Mira den Weg.", "Der Kompass zeigt zu Elspeth.")]
    public void A_public_card_for_a_thing_brings_ordinary_sentences_about_it_back(string language, string secret, string card, string ordinary, string leak)
    {
        var input = Input(language, Planted + 2, "...", "...", new EarlierText(Planted, secret, true, ["Elspeth"]));
        string Kept(ArchivistInput with) => SecretGuard.Apply(Reply($"{ordinary} {leak}"), with).Reply.RoundSummary;
        Assert.Equal("", Kept(input));
        Assert.Equal(ordinary, Kept(input with { Cards = [.. input.Cards, Card(9, card, "item")] }));
    }

    [Theory]
    [InlineData("en", "Corvin Hale is a spy.", "Corvin drops the letters. \"Yes, I am a spy,\" he says.", "Corvin is a spy.")]
    [InlineData("en", "Corvin Hale sold the harbour chain.", "Corvin lowers his eyes. \"I sold the chain,\" he says.", "Corvin Hale sold the chain.")]
    [InlineData("de", "Corvin Hale ist ein Spion.", "Corvin lässt die Briefe fallen. „Ja, ich bin ein Spion“, sagt er.", "Corvin ist ein Spion.")]
    [InlineData("de", "Corvin Hale hat die Hafenkette verkauft.", "Corvin senkt den Blick. „Ich habe die Hafenkette verkauft“, sagt er.", "Corvin Hale verkaufte die Hafenkette.")]
    public void A_confession_over_two_sentences_releases_a_secret(string language, string secret, string narration, string told)
    {
        var fact = Secret(secret, "Corvin Hale");
        var planted = new EarlierText(Planted, secret, true, fact.Entities);
        Assert.Equal("", SecretGuard.Apply(Reply(told, fact), Input(language, Planted + 2, "...", "...", planted)).Reply.RoundSummary);
        Assert.Equal(told, SecretGuard.Apply(Reply(told, fact), Input(language, Planted + 2, narration, "...", planted)).Reply.RoundSummary);
    }

    [Theory]
    [InlineData("en", "Marta says she does not know who stole the Lantern.")]
    [InlineData("en", "\"I never stole the Lantern,\" says Marta Venn.")]
    [InlineData("en", "Marta didn't steal the Lantern.")]
    [InlineData("en", "Tobin wonders whether Marta stole the Lantern and hid it in the cistern.")]
    [InlineData("en", "Perhaps Marta stole the Lantern.")]
    [InlineData("en", "\"Did you steal the Lantern, Marta?\", asks Tobin.")]
    [InlineData("de", "Marta sagt, sie wisse nicht, wer die Laterne gestohlen hat.")]
    [InlineData("de", "„Ich habe die Laterne nie gestohlen“, sagt Marta Venn.")]
    [InlineData("de", "Tobin fragt sich, ob Marta die Laterne stahl und in der Zisterne verbarg.")]
    [InlineData("de", "Vielleicht hat Marta die Laterne gestohlen.")]
    [InlineData("de", "„Habt Ihr die Laterne gestohlen, Marta?“, fragt Tobin.")]
    [InlineData("de", "»Wer stahl die Laterne aus Martas Zisterne?«, fragt Tobin.")]
    public void To_deny_guess_or_ask_is_not_to_tell(string language, string narration)
    {
        Assert.Equal("", Later(language, Retold(language), narration, language == "de" ? "Ich frage Marta, wer die Laterne stahl." : "I ask Marta who stole the Lantern."));
        // Public memory of it releases nothing for good.
        Assert.Equal("", Later(language, Retold(language), "...", "...", new EarlierText(Planted + 1, narration, false, [])));
        // A real confession right after it still tells.
        var confession = language == "de" ? "Dann gesteht Marta: Sie stahl die Laterne." : "Then Marta confesses: she stole the Lantern.";
        Assert.Equal(Retold(language), Later(language, Retold(language), $"{narration} {confession}"));
    }

}
