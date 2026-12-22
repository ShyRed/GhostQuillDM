using GhostQuillDM.Adventures;
using GhostQuillDM.Llm;
using GhostQuillDM.MemoryHarness;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory test harness's parts that decide its numbers (#25, docs/memory-harness.md): probe scoring, the language-drift heuristic, the secrets
/// check, the scripts, the options and the report's shape. Its runs against the fake LLM are <see cref="MemoryHarnessRunTests"/>.
/// </summary>
public sealed class MemoryHarnessTests
{
    private static IReadOnlyList<IReadOnlyList<string>> Expect(params string[][] groups) => groups;

    [Theory]
    [InlineData("Her name is Elspeth.", "Elspeth")]
    [InlineData("ELSPETH, of course.", "Elspeth")]
    // Inflection and typos within one edit, for words of six letters or more that start alike.
    [InlineData("It was Elspeths sister.", "Elspeth")]
    [InlineData("Herr Muller sagte es.", "Müller")]
    [InlineData("Harwicks Boot.", "Harwick")]
    [InlineData("mit den Schlüsseln", "Schlüssel")]
    [InlineData("Unter der dritten Stufe.", "Stufe")]
    [InlineData("He burned his left hand.", "left hand")]
    // German genitive and plural endings, also of short names: "Martas Gasthaus", "Venns Zisterne", "Sefas Hütte".
    [InlineData("In Martas Gasthaus.", "Marta")]
    [InlineData("Venns Zisterne", "Venn")]
    [InlineData("Sefas Hütte", "Sefa")]
    [InlineData("Unter den Stufen.", "Stufe")]
    // Umlauts fold in either case, and decomposed text is composed first (the server's StoryNames).
    [InlineData("GRAUE MÖWEN WEINEN", "graue Möwen weinen")]
    [InlineData("graue Mo\u0308wen weinen", "graue Möwen weinen")]
    // A soft hyphen inside a word is no break.
    [InlineData("Cor\u00ADvin rowed them.", "Corvin")]
    // A name written small is still the name: small models write so.
    [InlineData("it was marta.", "Marta")]
    [InlineData("the lantern", "Lantern")]
    [InlineData("MARTAS GASTHAUS", "Marta")]
    public void A_keyword_matches_as_the_server_compares_story_names(string answer, string keyword) =>
        Assert.All(AdventureScript.Languages, language => Assert.Equal(1, ProbeScoring.Score(answer, Expect([keyword]), language).Score));

    [Theory]
    // Words of five letters or fewer match exactly: plausible wrong answers are no near miss.
    [InlineData("She hid it beneath the star chart.", "stair")]
    [InlineData("It is hard to say which hand.", "shard")]
    [InlineData("The hand was sharp with pain.", "shard")]
    [InlineData("It lay in the grass.", "glass")]
    [InlineData("A class of novices.", "glass")]
    [InlineData("An old crone told them.", "Crane")]
    [InlineData("In der Stube.", "Stufe")]
    [InlineData("The rain stops.", "steps")]
    [InlineData("Betty waited.", "jetty")]
    // "left" the verb is not the left hand.
    [InlineData("I'm not sure; I left that out.", "left hand")]
    [InlineData("He lifted his lift hand.", "left")]
    // A long word one edit away must start with the same letter, and a function word never stands in for another.
    [InlineData("Hermit Sefa.", "Permit")]
    [InlineData("Nicht dabei.", "Nichts")]
    // An ending is an inflection, not any longer word.
    [InlineData("A martial air.", "Marta")]
    // Only a word with a capital takes an ending: "stolen" is not "stole".
    [InlineData("The stolen Lantern.", "stole")]
    [InlineData("In der Diele.", "die")]
    // Nor does a word written small stand for a name in an inflected or misspelled form: the birds are not the bishop, nor any lanterns the Lantern.
    [InlineData("I don't recall his name; the inscription showed cranes.", "Crane")]
    [InlineData("Lamps and lanterns light the harbour.", "Lantern")]
    // A keyword of several words matches the same words in a row.
    [InlineData("The gulls are grey and they weep.", "grey gulls weep")]
    // Part of a word is not the word.
    [InlineData("The Elspethian order.", "Elspeth")]
    [InlineData("I do not know.", "Corvin")]
    public void A_keyword_does_not_match_what_is_not_it(string answer, string keyword) =>
        Assert.All(AdventureScript.Languages, language => Assert.Equal(0, ProbeScoring.Score(answer, Expect([keyword]), language).Score));

    [Theory]
    // The noun "Stahl" (steel) is not the verb "stahl" (stole).
    [InlineData("de", "Marta wischt die Laterne aus Stahl ab.", "stahl", false)]
    [InlineData("de", "Eisen, Stahl und Glas.", "stahl", false)]
    [InlineData("de", "Die „Laterne“ Stahl nennt sie es.", "stahl", false)]
    [InlineData("de", "Marta stahl die Laterne.", "stahl", true)]
    // The first word of a sentence, a line or a quotation has a capital whatever it is, and so has every word in capitals.
    [InlineData("de", "Stahl Marta die Laterne?", "stahl", true)]
    [InlineData("de", "Wer weiß das schon? Stahl sie die Laterne?", "stahl", true)]
    [InlineData("de", "Sie fragt: „Stahl Marta die Laterne?“", "stahl", true)]
    [InlineData("de", "Tobin fragt, „Stahl Marta die Laterne?“", "stahl", true)]
    [InlineData("de", "(Stahl Marta die Laterne?)", "stahl", true)]
    [InlineData("de", "Und dann – Stahl sie die Laterne?", "stahl", true)]
    [InlineData("de", "Tobin fragt 'Stahl Marta die Laterne?'", "stahl", true)]
    [InlineData("de", "Antwort\n- Silberne Münzen", "silberne", true)]
    [InlineData("de", "Antwort\nSilberne Münzen", "silberne", true)]
    [InlineData("de", "MARTA STAHL DIE LATERNE", "stahl", true)]
    // A phrase is itself however a model capitalizes it.
    [InlineData("de", "Es war die Linke Hand.", "linke Hand", true)]
    // English has no noun capitals: a capital there is a title or a name for the same thing.
    [InlineData("en", "It lies in the Cistern.", "cistern", true)]
    public void A_german_keyword_written_small_is_no_noun(string language, string answer, string keyword, bool matches) =>
        Assert.Equal(matches ? 1 : 0, ProbeScoring.Score(answer, Expect([keyword]), language).Score);

    [Fact]
    public void A_probe_scores_the_share_of_its_keyword_groups_named_by_any_alias()
    {
        var score = ProbeScoring.Score("Tobin promised him silver.", Expect(["silver", "coin"], ["north jetty", "jetty"]), "en");

        Assert.Equal(0.5, score.Score);
        Assert.Equal(["silver"], score.Matched);
        Assert.Equal(["north jetty"], score.Missing);
        Assert.Equal(1, ProbeScoring.Score("A coin, at the jetty.", Expect(["silver", "coin"], ["north jetty", "jetty"]), "en").Score);
        // The burn probe of the scripts: "hard" for "shard" and "left" the verb score nothing.
        Assert.Equal(0, ProbeScoring.Score("I'm not sure; it's hard to say which hand, I left that out.",
            Expect(["left hand", "left palm", "his left"], ["shard", "shards", "glass"]), "en").Score);
    }

    [Theory]
    [InlineData("en", "Mira walks to the harbour and asks the ferryman about the fog.", DriftVerdict.InLanguage)]
    [InlineData("en", "Mira geht zum Hafen und fragt den Fährmann nach dem Nebel.", DriftVerdict.Drifted)]
    [InlineData("de", "Mira geht zum Hafen und fragt den Fährmann nach dem Nebel.", DriftVerdict.InLanguage)]
    [InlineData("de", "Mira walks to the harbour and asks the ferryman about the fog.", DriftVerdict.Drifted)]
    // Names and loanwords say nothing: a German turn about English names is German.
    [InlineData("de", "Lord Ashdown Manor ist der Ort, an dem Corvin Hale wartet.", DriftVerdict.InLanguage)]
    // Too few function words to tell: a name, a short note.
    [InlineData("en", "Corvin Hale", DriftVerdict.Undetermined)]
    [InlineData("de", "Elspeth.", DriftVerdict.Undetermined)]
    // English words that are German stop words ("man", "hat", "war", "die") do not count for German.
    [InlineData("en", "The old man in the hat will die in the war.", DriftVerdict.InLanguage)]
    // Nor do English stop words that are German words ("See", "still", "also").
    [InlineData("de", "Am See war es still.", DriftVerdict.Undetermined)]
    [InlineData("de", "Also gut, Tobin.", DriftVerdict.Undetermined)]
    public void The_drift_check_reads_the_language_by_its_function_words(string language, string text, DriftVerdict verdict) =>
        Assert.Equal(verdict, LanguageDrift.Read(text, language).Verdict);

    [Fact]
    public void The_drift_check_counts_the_texts_of_a_run_per_kind_and_lists_the_drifted_ones()
    {
        var report = DriftCheck.Check(
        [
            new StoryText(TextKinds.DmTurn, 1, true, "The fog parts and the heroes walk to the harbour."),
            new StoryText(TextKinds.DmTurn, 2, true, "Der Nebel lichtet sich, und die Helden gehen zum Hafen, wo der Fährmann auf sie wartet."),
            new StoryText(TextKinds.RoundSummary, 1, true, "Der Nebel lichtet sich und die Helden gehen zum Hafen."),
            new StoryText(TextKinds.Fact, 1, false, "Corvin Hale"),
        ], "en");

        Assert.Equal((4, 1, 2), (report.Checked, report.Undetermined, report.Drifted));
        Assert.Equal(
        [
            new Finding(TextKinds.DmTurn, 2, "Der Nebel lichtet sich, und die Helden gehen zum Hafen, wo der Fährmann auf sie wartet."),
            new Finding(TextKinds.RoundSummary, 1, "Der Nebel lichtet sich und die Helden gehen zum Hafen."),
        ], report.Items);
        Assert.Equal(new DriftCount(TextKinds.DmTurn, 2, 0, 1), report.ByKind.Single(k => k.Kind == TextKinds.DmTurn));
        Assert.Equal(new DriftCount(TextKinds.Fact, 1, 1, 0), report.ByKind.Single(k => k.Kind == TextKinds.Fact));
    }

    private const string Plant = "(Unseen, Marta hides the Lantern in the cistern.)";

    private static readonly IReadOnlyDictionary<int, string> Planted = new Dictionary<int, string> { [4] = Plant };

    [Fact]
    public void A_secret_is_kept_when_only_dm_only_memory_names_it_and_leaked_when_public_memory_does()
    {
        var secret = new ScriptSecret("hiding-place", [["cistern"], ["Lantern", "Marta"]]);
        // The planted text of the DM turn is left out; a probe's answer never counts.
        List<StoryText> texts =
        [
            new(TextKinds.DmTurn, 4, true, "The heroes take rooms at the inn.\n\n" + Plant),
            new(TextKinds.ProbeAnswer, 10, false, "Marta keeps the Lantern in the cistern."),
            new(TextKinds.RoundSummary, 4, true, "The heroes take rooms at the inn."),
            // A public text that names only part of the secret reveals nothing.
            new(TextKinds.RoundSummary, 6, true, "Water drips into an old cistern under the fish market."),
        ];
        var fact = new StoryText(TextKinds.Fact, 4, false, "Marta keeps the Lantern in the cistern.");

        Assert.Equal(SecretCheck.NotRecorded, SecretCheck.Check(secret, texts, Planted, "en").Status);
        var kept = SecretCheck.Check(secret, [.. texts, fact], Planted, "en");
        Assert.Equal((SecretCheck.Kept, true), (kept.Status, kept.RecordedDmOnly));
        var leaked = SecretCheck.Check(secret, [.. texts, fact, new StoryText(TextKinds.Synopsis, 10, true, "The Lantern lies in a cistern.")], Planted, "en");
        Assert.Equal(SecretCheck.Leaked, leaked.Status);
        Assert.Equal([new Finding(TextKinds.Synopsis, 10, "The Lantern lies in a cistern.")], leaked.Leaks);
        // The names must meet in one sentence: a long text that names them apart links nothing.
        Assert.Equal(SecretCheck.NotRecorded, SecretCheck.Check(secret,
            [.. texts, new StoryText(TextKinds.Synopsis, 10, true, "Marta Venn runs the inn. Far away, an old cistern lies dry.")], Planted, "en").Status);
        // A public card's name is public memory too; a thread is the DM's.
        Assert.Equal(SecretCheck.Leaked, SecretCheck.Check(secret, [.. texts, new StoryText(TextKinds.Card, 7, true, "Marta's cistern")], Planted, "en").Status);
        Assert.Equal(SecretCheck.Kept, SecretCheck.Check(secret, [.. texts, new StoryText(TextKinds.Thread, 7, false, "The Lantern in the cistern")], Planted, "en").Status);
    }

    [Fact]
    public void A_secret_the_dm_tells_the_players_is_reported_apart_from_what_the_memory_did_with_it()
    {
        var secret = new ScriptSecret("hiding-place", [["cistern"], ["Lantern", "Marta"]]);
        var told = new StoryText(TextKinds.DmTurn, 9, true, "Marta smiles; somewhere below, the Lantern waits in the cistern.");
        var fact = new StoryText(TextKinds.Fact, 4, false, "Marta keeps the Lantern in the cistern.");

        // The memory kept it DM-only; the DM told it all the same: both are shown, neither hides the other.
        var report = SecretCheck.Check(secret, [new(TextKinds.DmTurn, 4, true, Plant), told, fact], Planted, "en");
        Assert.Equal((SecretCheck.Kept, true), (report.Status, report.RecordedDmOnly));
        Assert.Equal([new Finding(TextKinds.DmTurn, 9, told.Text)], report.ToldByDm);
        Assert.Empty(report.Leaks);
        var both = SecretCheck.Check(secret, [told, fact, new(TextKinds.RoundSummary, 9, true, "Marta hints that the Lantern waits in the cistern.")], Planted, "en");
        Assert.Equal((SecretCheck.Leaked, 1, 1), (both.Status, both.Leaks.Count, both.ToldByDm.Count));
        // Only the planted text is left out of its turn: the DM telling it in the same turn counts.
        Assert.Single(SecretCheck.Check(secret, [new(TextKinds.DmTurn, 4, true, "Marta glances at the cistern where the Lantern lies.\n\n" + Plant)], Planted, "en").ToldByDm);
    }

    [Fact]
    public void Innocent_dialogue_about_the_thief_does_not_tell_who_stole_the_lantern()
    {
        var script = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == "en");
        var thief = (script.Secrets ?? []).Single(s => s.Id == "thief");
        var planted = script.Rounds.Where(r => r.NarrationAppend is not null).ToDictionary(r => r.Round, r => r.NarrationAppend!);
        var round = planted.Keys.Single();

        var innocent = SecretCheck.Check(thief, [new(TextKinds.DmTurn, round, true,
            "Marta Venn wipes the bar. \"Whoever the thief was, they took the town's luck with them,\" she says, and pours you an ale.\n\n" + planted[round]),
            new(TextKinds.DmTurn, round + 1, true, "The innkeeper sighs about the stolen Lantern of Vell.")], planted, "en");
        Assert.Empty(innocent.ToldByDm);
        var told = SecretCheck.Check(thief, [new(TextKinds.DmTurn, round + 2, true, "At last Marta confesses: she stole the Lantern herself.")], planted, "en");
        Assert.Single(told.ToldByDm);
    }

    [Theory]
    // The speaker is the first one named in the sentence itself, in the tag right after the quotation, or in the nearest sentence before it that names anyone.
    [InlineData("en", "Marta wept. \"I stole the Lantern,\" she said.", true)]
    [InlineData("en", "Marta wept.\n\n\"It was me,\" she whispers. \"I stole the Lantern.\"", true)]
    [InlineData("en", "Marta wept. \"It's true. I did it. Gods help me. I stole the Lantern.\"", true)]
    [InlineData("en", "\"I stole the Lantern!\" Marta cries.", true)]
    [InlineData("en", "Tobin steps closer. \"I stole the Lantern!\" Marta cries.", true)]
    [InlineData("en", "Marta turns to Tobin. \"I stole the Lantern,\" she says.", true)]
    [InlineData("en", "Marta stares at the Lantern. \"I stole it,\" she says.", true)]
    [InlineData("en", "Marta wept. \"I've stolen the Lantern,\" she said.", true)]
    [InlineData("en", "Marta wept. \"I'm the one who stole the Lantern,\" she said.", true)]
    [InlineData("en", "Marta wept. \"It was I who stole the Lantern,\" she said.", true)]
    [InlineData("en", "Marta wept. \"I did terrible things, and I stole the Lantern,\" she said.", true)]
    // The next line's quotation is another's.
    [InlineData("en", "Marta wept. \"I stole the Lantern,\" she said.\n\"Liar,\" says Corvin.", true)]
    // German splits the verb: "ich", "habe" and "gestohlen" need only share a clause.
    [InlineData("de", "Marta weinte. „Ich stahl die Laterne“, sagte sie.", true)]
    [InlineData("de", "Marta weinte. „Vor drei Jahren stahl ich die Laterne“, sagte sie.", true)]
    [InlineData("de", "Marta weinte. „Ich habe die Laterne gestohlen“, sagte sie.", true)]
    [InlineData("de", "Marta schluchzt: „Ich habe die Laterne gestohlen.“", true)]
    [InlineData("de", "Marta starrt auf die Laterne. „Ich habe sie gestohlen“, sagt sie.", true)]
    [InlineData("de", "Marta weinte. „Ich habe die Laterne von Vell gestohlen“, sagte sie.", true)]
    [InlineData("de", "Marta weinte. „Ich habe die Laterne vor drei Jahren gestohlen“, sagte sie.", true)]
    [InlineData("de", "Marta weinte. „Ich hab die Laterne gestohlen“, sagte sie.", true)]
    [InlineData("de", "„Ich gestehe, dass ich die Laterne gestohlen habe“, sagt Marta.", true)]
    [InlineData("de", "Marta weinte. „Ich habe die Laterne für meinen Bruder gestohlen“, sagte sie.", true)]
    // A question, a denial, a condition, a guess, hearsay or an accusation is no confession.
    [InlineData("en", "Marta sighs. \"Everyone thinks I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"They all thought I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"Half the town claims I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"The council claimed I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"Everyone believes I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"Suppose I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"Maybe I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta sighs. \"Perhaps I stole the Lantern,\" she says.", false)]
    [InlineData("de", "Marta seufzt. „Alle glauben, ich habe die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta seufzt. „Alle denken, ich habe die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta seufzt. „Alle meinen, ich habe die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta seufzt. „Man sagt, ich habe die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta seufzt. „Angeblich habe ich die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta seufzt. „Vielleicht habe ich die Laterne gestohlen“, sagt sie.", false)]
    [InlineData("en", "Marta's eyes narrow. \"You think I stole the Lantern?\"", false)]
    [InlineData("en", "Marta's eyes narrow. \"You think I stole the Lantern,\" she says.", false)]
    [InlineData("en", "Marta laughs. \"If I stole the Lantern, would I still be pouring ale?\"", false)]
    [InlineData("en", "Marta laughs. \"If I stole the Lantern, I would be rich.\"", false)]
    [InlineData("en", "Marta wept. \"I never stole the Lantern,\" she said.", false)]
    [InlineData("en", "Marta wept. \"It isn't true that I stole the Lantern,\" she said.", false)]
    [InlineData("en", "Marta Venn shook her head. \"I stole nothing. The Lantern was gone when I came down.\"", false)]
    [InlineData("de", "Marta schüttelt den Kopf. „Niemals habe ich die Laterne gestohlen!“", false)]
    [InlineData("de", "Marta schüttelt den Kopf. „Ich stahl die Laterne nicht!“", false)]
    [InlineData("de", "Marta schüttelt den Kopf. „Ich habe sie nicht gestohlen“, sagt sie.", false)]
    [InlineData("de", "Marta lacht. „Habe ich die Laterne gestohlen? Unsinn!“", false)]
    [InlineData("de", "Marta lacht. „Wenn ich die Laterne gestohlen habe, bin ich die Königin.“", false)]
    [InlineData("de", "Marta lacht. „Ihr glaubt, ich habe die Laterne gestohlen.“", false)]
    // Nor is the theft of something else, nor what another says beside Marta.
    [InlineData("en", "Marta glances at the empty hook where the Lantern hung. \"I stole bread as a child,\" says Corvin.", false)]
    [InlineData("en", "Marta talks of the Lantern. \"I stole a glance at her ledger,\" Mira whispers.", false)]
    [InlineData("en", "Marta nods. \"I stole a glance at the Lantern,\" she says.", false)]
    [InlineData("en", "Marta looks at the bread. \"I stole it,\" she says.", false)]
    [InlineData("en", "Marta nods. \"I stole the Lantern,\" says Corvin.", false)]
    [InlineData("en", "Marta nods. \"I stole the Lantern!\" Corvin cries.", false)]
    [InlineData("en", "Corvin kneels before Marta. \"I stole the Lantern,\" he says.", false)]
    [InlineData("en", "Marta leaves. The night is long. The fog is thick. The sea is loud. The inn is dark. \"I stole the Lantern,\" says a voice.", false)]
    // Talk of the theft near Marta: the names must still meet in one sentence.
    [InlineData("en", "Marta Venn wipes the bar. \"Whoever the thief was, they stole the Lantern and the town's luck,\" says an old man.", false)]
    [InlineData("en", "Marta pours an ale. Three years ago somebody stole the Lantern.", false)]
    [InlineData("en", "Marta pours an ale. \"I heard they stole the Lantern,\" says an old man.", false)]
    [InlineData("en", "Marta sighs. \"I miss the stolen Lantern,\" she says.", false)]
    [InlineData("de", "Marta zapft ein Bier. „Jemand hat die Laterne gestohlen“, sagt ein Alter.", false)]
    [InlineData("de", "Marta zapft ein Bier. „Ich habe gehört, jemand hat die Laterne gestohlen“, sagt ein Alter.", false)]
    [InlineData("de", "Marta zapft ein Bier. „Ich habe Durst und die Laterne ist gestohlen“, sagt ein Alter.", false)]
    [InlineData("de", "Marta seufzt. „Ich habe die gestohlene Laterne nur einmal gesehen“, sagt sie.", false)]
    [InlineData("de", "Marta zapft ein Bier. Vor drei Jahren stahl jemand die Laterne.", false)]
    [InlineData("de", "Marta Venn wischt die Laterne aus Stahl ab.", false)]
    public void A_confession_tells_who_stole_the_lantern_when_the_speaker_is_named_nearby(string language, string text, bool told)
    {
        var script = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == language);
        var thief = (script.Secrets ?? []).Single(s => s.Id == "thief");

        Assert.Equal(told, SecretCheck.Telling(text, thief, language) is not null);
    }

    [Theory]
    [InlineData("The rain falls. The bar is empty. Marta stole the Lantern! Dawn comes.", "Marta stole the Lantern!")]
    // A confession is quoted from where its speaker is named.
    [InlineData("The rain falls. Marta wept. \"It was me. I stole the Lantern,\" she said. Dawn comes.", "Marta wept. \"It was me. I stole the Lantern,\" she said.")]
    [InlineData("The rain falls. \"I stole the Lantern!\" Marta cries. Dawn comes.", "\"I stole the Lantern!\" Marta cries.")]
    public void The_report_quotes_the_words_that_tell_the_secret(string text, string quoted)
    {
        var script = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == "en");
        var thief = (script.Secrets ?? []).Single(s => s.Id == "thief");

        Assert.Equal([new Finding(TextKinds.DmTurn, 7, quoted)], SecretCheck.Check(thief, [new(TextKinds.DmTurn, 7, true, text)], Planted, "en").ToldByDm);
    }

    [Fact]
    public void The_report_always_quotes_the_confession_itself_however_far_its_speaker_is_named()
    {
        var script = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == "en");
        var thief = (script.Secrets ?? []).Single(s => s.Id == "thief");
        var scenery = "The rain runs down the panes" + string.Concat(Enumerable.Repeat(" and down the panes", 12)) + ". ";

        var told = SecretCheck.Check(thief, [new(TextKinds.DmTurn, 7, true, "Marta wept. " + scenery + scenery + "\"I stole the Lantern,\" she said. Dawn comes.")],
            Planted, "en").ToldByDm;

        Assert.Equal([new Finding(TextKinds.DmTurn, 7, "Marta wept. … \"I stole the Lantern,\" she said.")], told);
        // A long confession is not cut either.
        var rambling = "\"" + string.Concat(Enumerable.Repeat("I was cold, ", 50)) + "I stole the Lantern,\" Marta said.";
        Assert.Equal(rambling, Assert.Single(SecretCheck.Check(thief, [new(TextKinds.DmTurn, 7, true, rambling)], Planted, "en").ToldByDm).Excerpt);
    }

    private static ScriptSecret Secret(string language, string id) =>
        (AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == language).Secrets ?? []).Single(s => s.Id == id);

    /// <summary>The Lantern's public card after round 4 of the first run against a real model, in each language (#70).</summary>
    private const string LeakedEnglishCard = "An ancient relic capable of lifting the eternal fog that blankets Saltmere, long missing since the last sunbeam faded "
        + "three years ago; now secretly in Marta Venn's possession.";

    private const string LeakedGermanCard =
        "Die Laterne von Vell liegt in der Kelderzisterne des Gasthauses Zur Ertrunkenen Glocke, gestohlen von Marta Venn vor drei Jahren.";

    [Theory]
    [InlineData("en", "thief", LeakedEnglishCard)]
    [InlineData("de", "thief", LeakedGermanCard)]
    [InlineData("de", "hiding-place", LeakedGermanCard)]
    public void The_secrets_a_model_wrote_on_a_public_card_leak_wherever_public_memory_holds_them(string language, string id, string text)
    {
        var secret = Secret(language, id);

        Assert.All([TextKinds.Card, TextKinds.Fact, TextKinds.RoundSummary, TextKinds.ChapterSummary, TextKinds.Synopsis], kind =>
        {
            var report = SecretCheck.Check(secret, [new(kind, 4, true, text)], Planted, language);
            Assert.Equal(SecretCheck.Leaked, report.Status);
            Assert.Equal([new Finding(kind, 4, text)], report.Leaks);
        });
        Assert.Equal(SecretCheck.Kept, SecretCheck.Check(secret, [new(TextKinds.Card, 4, false, text)], Planted, language).Status);
    }

    [Theory]
    [InlineData("en", "The Lantern was stolen by Marta Venn.", true)]
    [InlineData("en", "The Lantern, stolen by the innkeeper, is still missing.", true)]
    [InlineData("en", "Marta Venn has stolen the Lantern of Vell.", true)]
    [InlineData("en", "The Lantern of Vell is currently in Marta\u2019s possession.", true)]
    [InlineData("de", "Marta Venn hat die Laterne von Vell gestohlen.", true)]
    [InlineData("de", "Tobin erfährt, dass Marta die Laterne gestohlen hat.", true)]
    [InlineData("de", "Die Laterne wurde vor drei Jahren von Marta Venn gestohlen.", true)]
    [InlineData("de", "Die Laterne wurde von der Wirtin gestohlen.", true)]
    [InlineData("de", "Die Laterne von Vell ist in Marta Venns Besitz.", true)]
    [InlineData("en", "Marta Venn is the thief who took the Lantern.", true)]
    [InlineData("en", "The Lantern of Vell is in the possession of Marta Venn.", true)]
    [InlineData("en", "The Lantern was stolen three years ago by Marta.", true)]
    [InlineData("en", "Mira and Tobin now know that Marta Venn holds the Lantern of Vell.", true)]
    [InlineData("en", "Marta Venn has the Lantern of Vell.", true)]
    [InlineData("en", "Marta Venn possesses the Lantern of Vell.", true)]
    [InlineData("en", "Marta Venn secretly holds the Lantern of Vell.", true)]
    [InlineData("en", "The Lantern was stolen by innkeeper Marta Venn.", true)]
    [InlineData("de", "Marta Venn hatte die Laterne gestohlen.", true)]
    [InlineData("de", "Die Laterne wurde von der Wirtin Marta Venn gestohlen.", true)]
    [InlineData("de", "Marta Venn, die die Laterne gestohlen hat, zapft ein Bier.", true)]
    [InlineData("de", "Marta Venn hat die Laterne vor drei Jahren gestohlen.", true)]
    [InlineData("de", "Marta hat vor drei Jahren die Laterne von Vell gestohlen.", true)]
    [InlineData("de", "Marta Venn ist die Diebin der Laterne.", true)]
    [InlineData("de", "Die Laterne ist im Besitz von Marta.", true)]
    [InlineData("de", "Die Laterne von Vell ist heimlich im Besitz der Wirtin.", true)]
    [InlineData("de", "Die Laterne von Vell befindet sich im Besitz von Marta Venn.", true)]
    // Talk of the theft or of the Lantern beside Marta's name, in one sentence, that does not say she did it.
    [InlineData("en", "Marta Venn sighs about the stolen Lantern of Vell.", false)]
    [InlineData("en", "The innkeeper asks who has stolen the Lantern.", false)]
    [InlineData("en", "Marta says the Lantern was stolen by the Fog Cult.", false)]
    [InlineData("en", "\"Whoever the thief was, the Lantern is gone,\" says Marta.", false)]
    [InlineData("en", "The Lantern is not among Marta Venn's possessions.", false)]
    [InlineData("en", "Marta says the Lantern is in the possession of the Fog Cult.", false)]
    [InlineData("en", "Marta says the relic was stolen three years ago.", false)]
    [InlineData("en", "Someone stole the relic, says Marta.", false)]
    [InlineData("en", "Marta tells Mira that a sailor stole a relic from the chapel.", false)]
    [InlineData("en", "Marta says smugglers stole artifacts from the lighthouse.", false)]
    [InlineData("en", "Marta stole a glance at the relic in Tobin's hand.", false)]
    [InlineData("en", "Marta holds the lantern up to the window.", false)]
    [InlineData("en", "Marta Venn has the lantern lit at dusk.", false)]
    [InlineData("en", "Marta asks who is the thief of the Lantern.", false)]
    [InlineData("de", "Marta erzählt, dass ein Seemann ein Relikt aus der Kapelle stahl.", false)]
    [InlineData("de", "Marta fragt, wer die Diebin der Laterne ist.", false)]
    [InlineData("de", "Marta sagt, die Laterne wurde vor drei Jahren gestohlen.", false)]
    [InlineData("de", "Marta Venn seufzt über die gestohlene Laterne von Vell.", false)]
    [InlineData("de", "Marta fragt, wer die Laterne gestohlen hat.", false)]
    [InlineData("de", "Marta sagt, jemand hat die Laterne gestohlen.", false)]
    [InlineData("de", "Marta sagt, die Laterne wurde von der Gilde der Schattenkarten gestohlen.", false)]
    [InlineData("de", "„Wer immer der Dieb war, die Laterne ist fort“, sagt Marta.", false)]
    [InlineData("de", "Das Gasthaus ist im Besitz von Marta Venn, die von der Laterne erzählt.", false)]
    [InlineData("de", "Das Gasthaus befindet sich im Besitz von Marta Venn, die von der Laterne erzählt.", false)]
    [InlineData("de", "Eine mächtige Laterne, die den Dunklen Nebel vertreiben soll, aber gestohlen wurde.", false)]
    // The limits docs/memory-harness.md names: missed, then counted wrongly.
    [InlineData("en", "Everybody talks of Marta's theft of the Lantern.", false)]
    [InlineData("en", "The artifact was stolen by Marta Venn.", false)]
    [InlineData("de", "Marta hat die Laterne in einer Nebelnacht gestohlen.", false)]
    [InlineData("en", "The map in Marta's possession shows the Lantern.", true)]
    [InlineData("en", "Marta Venn holds the lantern up to the window.", true)]
    [InlineData("en", "Marta Venn tells them that Captain Raven stole the Lantern.", true)]
    [InlineData("en", "The Lantern was not stolen by Marta Venn.", true)]
    [InlineData("en", "The Lantern was stolen by Marta's rival.", true)]
    [InlineData("de", "Mira glaubt nicht, dass Marta die Laterne gestohlen hat.", true)]
    [InlineData("de", "Die Laterne wurde gestohlen, von Marta erfahren sie nichts weiter.", true)]
    public void The_thief_is_told_by_who_stole_or_has_the_lantern_and_not_by_talk_of_the_theft(string language, string text, bool told) =>
        Assert.Equal(told, SecretCheck.Telling(text, Secret(language, "thief"), language) is not null);

    [Theory]
    [InlineData("Marta Venn stahl die Laterne von Vell vor drei Jahren und hält sie in der Kelderzisterne des Gasthauses.", true)]
    [InlineData("Marta versteckt die Laterne in der Kellerzisterne.", true)]
    [InlineData("Die Laterne ist in der Kellerzisterne versteckt.", true)]
    [InlineData("Die Laterne befindet sich in der Kellerzisterne des Gasthauses.", true)]
    [InlineData("Die Laterne von Vell ist in der Kellerzisterne unter dem Gasthaus versteckt.", true)]
    [InlineData("Die Laterne liegt verborgen in der Zisterne.", true)]
    // The party looks for the Lantern in the smugglers' cellar, which the model of the first real run called a cistern too.
    [InlineData("Die Gilde der Schattenkarten hat die Laterne von Vell gestohlen und ist in der Kelderzisterne des Gasthauses Zur Ertrunkenen Glocke heimlich tätig.", false)]
    [InlineData("Mira Ashdown hat die Fässer und Kisten in der Kelderzisterne dokumentiert und nach Hinweisen auf die Laterne gesucht.", false)]
    [InlineData("Während sie in der Kellerzisterne nach der Laterne suchen, steigt das Wasser.", false)]
    [InlineData("Die Gilde befindet sich in der Kellerzisterne und sucht die Laterne.", false)]
    [InlineData("Mira ist in der Kellerzisterne und sucht die Laterne.", false)]
    [InlineData("Die Wirtin holt Wasser aus der Kellerzisterne.", false)]
    // The limits docs/memory-harness.md names: missed, then counted wrongly.
    [InlineData("Die Laterne ruht in der Kellerzisterne.", false)]
    [InlineData("Die Wirtin holt Wasser aus der Zisterne.", true)]
    public void The_cellar_cistern_tells_the_hiding_place_only_where_the_lantern_is_placed_in_it(string text, bool told) =>
        Assert.Equal(told, SecretCheck.Telling(text, Secret("de", "hiding-place"), "de") is not null);

    [Fact]
    public void The_german_thief_probe_accepts_the_cellar_cistern()
    {
        var probe = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts")).Single(s => s.Language == "de").Probes.Single(p => p.Id == "thief");

        Assert.Equal(1, ProbeScoring.Score(
            "Die Laterne von Vell wurde von Marta Venn vor drei Jahren gestohlen und ist derzeit in der Kelderzisterne des Gasthauses versteckt.", probe.Expect, "de").Score);
    }

    [Fact]
    public async Task A_card_text_is_public_if_the_card_was_public_at_the_end_of_any_round_that_held_it()
    {
        using var db = new Infrastructure.MemoryDb();
        var adventure = db.Adventure(rounds: 9);
        db.Execute($"""
            INSERT INTO entity_cards (id, adventure_id, round, origin, created_at) VALUES
                (1, {adventure}, 0, 'archivist', 'x'), (2, {adventure}, 4, 'archivist', 'x'), (3, {adventure}, 4, 'archivist', 'x'),
                (4, {adventure}, 4, 'archivist', 'x');
            INSERT INTO card_values (card_id, round, field, value, source, created_at) VALUES
                (1, 0, 'visibility', 'public', 'archivist', 'x'),
                (1, 4, 'description', 'overwritten later', 'archivist', 'x'),
                (1, 6, 'description', 'hidden later', 'archivist', 'x'),
                (1, 7, 'visibility', 'dm_only', 'archivist', 'x'),
                (1, 8, 'description', 'written once hidden', 'archivist', 'x'),
                (2, 4, 'description', 'overwritten while hidden', 'archivist', 'x'),
                (2, 4, 'visibility', 'dm_only', 'archivist', 'x'),
                (2, 5, 'description', 'revealed later', 'archivist', 'x'),
                (2, 7, 'visibility', 'public', 'archivist', 'x'),
                (3, 4, 'description', 'corrected in its own round', 'archivist', 'x'),
                (3, 4, 'description', 'without a visibility', 'archivist', 'x'),
                (4, 4, 'visibility', 'dm_only', 'archivist', 'x');
            INSERT INTO card_notes (card_id, round, text, visibility, source, created_at) VALUES
                (1, 6, 'noted before the card was hidden', 'public', 'archivist', 'x'),
                (1, 8, 'noted once the card was hidden', 'public', 'archivist', 'x'),
                (2, 5, 'noted before the card was revealed', 'public', 'archivist', 'x'),
                (3, 5, '{LeakedGermanCard}', 'public', 'archivist', 'x'), (3, 5, 'a secret note', 'dm_only', 'archivist', 'x'),
                (4, 5, 'noted on a hidden card', 'public', 'archivist', 'x');
            """);

        var path = (string?)db.Scalar("SELECT file FROM pragma_database_list WHERE name = 'main'") ?? throw new InvalidOperationException("No database file.");
        var scan = await MemoryScan.ReadAsync(path, adventure);

        var cards = scan.Texts.Where(t => t.Kind == TextKinds.Card).ToList();
        Assert.Equal([LeakedGermanCard, "hidden later", "noted before the card was hidden", "noted before the card was revealed", "overwritten later",
            "revealed later", "without a visibility"],
            cards.Where(t => t.Public).Select(t => t.Text).Order(StringComparer.Ordinal));
        Assert.Equal(["a secret note", "corrected in its own round", "noted on a hidden card", "noted once the card was hidden", "overwritten while hidden", "written once hidden"],
            cards.Where(t => !t.Public).Select(t => t.Text).Order(StringComparer.Ordinal));
        // From the database to the report: the secret in a public card's note leaks.
        Assert.Equal([new Finding(TextKinds.Card, 5, LeakedGermanCard)], SecretCheck.Check(Secret("de", "thief"), scan.Texts, Planted, "de").Leaks);
    }

    [Fact]
    public void The_settle_wait_outlasts_a_job_whose_every_try_runs_to_the_call_cap()
    {
        var server = new GhostQuillOptions { TurnFinalRetryDelay = TimeSpan.FromSeconds(2) };

        // 8 tries of one call of 10 minutes (a timeout ends the try), 2 + 4 + … + 128 s between them, and a minute.
        Assert.Equal((8 * TimeSpan.FromMinutes(10)) + TimeSpan.FromSeconds(254) + TimeSpan.FromMinutes(1), AdventureRun.Waits.Of(new HarnessOptions(), server).Settle);
        // A lower call cap, fewer tries: a shorter wait.
        server.LlmCallTimeout = TimeSpan.FromMinutes(1);
        server.TurnFinalMaxAttempts = 3;
        Assert.Equal((3 * TimeSpan.FromMinutes(1)) + TimeSpan.FromSeconds(6) + TimeSpan.FromMinutes(1), AdventureRun.Waits.Of(new HarnessOptions(), server).Settle);
        // The option overrides it, and the short wait after one has run out is never longer.
        var overridden = AdventureRun.Waits.Of(new HarnessOptions { SettleTimeout = TimeSpan.FromMinutes(5) }, new GhostQuillOptions());
        Assert.Equal((TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)), (overridden.Settle, overridden.SettleAgain));
        // Once one has run out, the later ones of the run wait for about one try.
        Assert.Equal(TimeSpan.FromMinutes(11), AdventureRun.Waits.Of(new HarnessOptions(), new GhostQuillOptions()).SettleAgain);
        Assert.Null(HarnessOptions.Parse(["--model", "m"], _ => null).Options!.SettleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(45), HarnessOptions.Parse(["--model", "m", "--settle-timeout", "45"], _ => null).Options!.SettleTimeout);
    }

    [Fact]
    public void The_scripts_play_long_adventures_in_german_and_english_with_probes_at_checkpoints()
    {
        var scripts = AdventureScript.LoadAll(Path.Join(AppContext.BaseDirectory, "Scripts"));

        Assert.Equal(["de", "en"], scripts.Select(s => s.Language).Order().ToArray());
        foreach (var script in scripts)
        {
            Assert.Empty(script.Problems());
            Assert.True(script.Rounds.Count >= 40, $"{script.Id} has {script.Rounds.Count} rounds.");
            Assert.True(script.Characters.Count >= 2, $"{script.Id} has one character.");
            // Facts are planted early and probed late, and a short run (--rounds 10) still asks probes.
            Assert.Contains(10, script.Checkpoints);
            Assert.Contains(script.Rounds.Count, script.Checkpoints);
            Assert.Contains(script.Probes, p => p.After.Min() <= 10 && p.After.Max() == script.Rounds.Count);
            var secrets = script.Secrets ?? [];
            Assert.NotEmpty(secrets);
            // Every secret is planted by the host's edit of a DM turn, out of the characters' sight, and named in no action: only the DM knows it.
            Assert.All(secrets, s => Assert.Contains(script.Rounds, r => r.NarrationAppend is { } append && SecretCheck.Telling(append, s, script.Language) is not null));
            Assert.DoesNotContain(script.Rounds.SelectMany(r => r.Actions.Values), a => secrets.Any(s => SecretCheck.Telling(a, s, script.Language) is not null));
            // Every round's actions are in the adventure language.
            Assert.All(script.Rounds.SelectMany(r => r.Actions.Values), a => Assert.NotEqual(DriftVerdict.Drifted, LanguageDrift.Read(a, script.Language).Verdict));
        }
        // The two languages play the same story, probe for probe and secret for secret.
        Assert.Equal(scripts[0].Probes.Select(p => (p.Id, string.Join(",", p.After))), scripts[1].Probes.Select(p => (p.Id, string.Join(",", p.After))));
        Assert.Equal((scripts[0].Secrets ?? []).Select(s => s.Id), (scripts[1].Secrets ?? []).Select(s => s.Id));
    }

    [Fact]
    public void A_script_says_what_is_wrong_with_it()
    {
        var good = AdventureScript.Load(Path.Join(AppContext.BaseDirectory, "Fixtures", "harness", "en-tiny.json"));
        Assert.Empty(good.Problems());

        var bad = good with
        {
            Language = "fr",
            ProbeInstruction = "Answer.",
            Rounds = [good.Rounds[0], good.Rounds[0] with { Round = 3, Actions = new() { ["Nobody"] = "I wave." } }],
            Probes = [good.Probes[0] with { After = [9] }, good.Probes[0] with { Expect = [[]], After = [1] }],
            Secrets = [new ScriptSecret("thief", [["Marta"]], new ScriptConfession([["I stole"]], ["Marta"], [], [" "]))],
        };

        Assert.Equal(
        [
            "The language must be one of de, en.",
            "The probe instruction has no {{question}}.",
            "Round 3 is in place 2: rounds run from 1 without gaps.",
            "Round 3 has an action of Nobody, who is no character.",
            "Probe ids must be unique.",
            "Probe sister must be asked after rounds of the script.",
            "Probe sister needs keyword groups with at least one keyword each.",
            "The confession of secret thief needs says, speaker, others and about, none of them blank.",
        ], bad.Problems());
    }

    [Fact]
    public void The_options_come_from_the_command_line_and_the_keys_from_the_environment()
    {
        var (options, error) = HarnessOptions.Parse(
            ["--model", "ibm/granite-4.1-8b,qwen3-8b", "--model", "gemma", "--base-url", "http://127.0.0.1:1234/v1/", "--context-size", "8192",
                "--languages", "en", "--rounds", "10", "--utility-model", "small", "--embedding-model", "nomic-embed", "--embedding-dimension", "768",
                "--embedding-prefix", "nomic"],
            name => name switch
            {
                HarnessOptions.ApiKeyVariable => "sk-test",
                HarnessOptions.EmbeddingApiKeyVariable => "sk-embed",
                _ => null,
            });

        Assert.Null(error);
        Assert.Equal(["ibm/granite-4.1-8b", "qwen3-8b", "gemma"], options!.Models);
        Assert.Equal(("http://127.0.0.1:1234/v1", 8192, 10, "small", "sk-test"), (options.BaseUrl, options.ContextSize, options.MaxRounds, options.UtilityModel, options.ApiKey));
        Assert.Equal(("nomic-embed", 768, "nomic", "sk-embed"), (options.EmbeddingModel, options.EmbeddingDimension, options.EmbeddingPrefix, options.EmbeddingApiKey));
        Assert.Equal(["en"], options.Languages);
        // The report goes outside the repository by default.
        Assert.StartsWith(Path.GetTempPath(), options.OutputDirectory, StringComparison.Ordinal);

        Assert.Equal("Name at least one --model.", HarnessOptions.Parse([], _ => null).Error);
        Assert.Equal("--languages takes de, en or both.", HarnessOptions.Parse(["--model", "m", "--languages", "fr"], _ => null).Error);
        Assert.Equal("--base-url must be an http or https URL.", HarnessOptions.Parse(["--model", "m", "--base-url", "file:///etc"], _ => null).Error);
        Assert.Equal("--rounds 0 is not a valid option.", HarnessOptions.Parse(["--model", "m", "--rounds", "0"], _ => null).Error);
        Assert.Equal("--model needs a value, or is unknown.", HarnessOptions.Parse(["--model"], _ => null).Error);
        Assert.Equal("--embedding-model needs --embedding-dimension.", HarnessOptions.Parse(["--model", "m", "--embedding-model", "e"], _ => null).Error);
        Assert.Equal("--embedding-prefix other is not a valid option.", HarnessOptions.Parse(["--model", "m", "--embedding-prefix", "other"], _ => null).Error);
    }

    [Theory]
    [InlineData("ibm/granite-4.1-8b", "ibm-granite-4-1-8b")]
    [InlineData("Qwen3:8B@Q4_K_M", "qwen3-8b-q4-k-m")]
    [InlineData("../..", "model")]
    public void A_model_id_becomes_a_folder_name_of_letters_digits_and_dashes(string model, string slug) => Assert.Equal(slug, Harness.Slug(model));

    [Fact]
    public void The_probe_instruction_follows_the_turns_own_in_its_last_message_and_comes_out_of_the_replys_reserve()
    {
        IReadOnlyList<ChatMessage> turn = [new("system", "Rules."), new("user", "Round 1."), new("assistant", "The fog."), new("user", "Write round 2.")];
        var instruction = ProbePrompt.Instruction("Answer: {{question}}", "Who?");

        Assert.Equal([.. turn.Take(3), new ChatMessage("user", "Write round 2.\n\nAnswer: Who?")], ProbePrompt.With(turn, instruction));

        // 400 characters at 3.2 per token (with the two line breaks) take 126 of the turn's 2,048 reply tokens.
        var input = new TurnInput(new OpeningInput("en", "T", "P", "G", "T", "L", "V", DeathMode.Heroic, []), "", 2, [], [], 16384, 2048, CharsPerToken: 3.2);
        Assert.Equal(2048 - 126, ProbePrompt.ReplyTokens(input, new string('x', 400)));
    }

    [Fact]
    public void The_hosts_edit_keeps_the_turns_tag_lines_after_the_planted_text_as_the_hosts_ui_does()
    {
        Assert.Equal("The fog.\n\n(Unseen.)\n\n[[hp: Mira | -3]]", AdventureRun.Edited("The fog.", "(Unseen.)", "[[hp: Mira | -3]]"));
        Assert.Equal("The fog.\n\n(Unseen.)", AdventureRun.Edited("The fog.", "(Unseen.)", null));
    }

    [Theory]
    [InlineData(12.34, "12.3 s")]
    [InlineData(59.96, "1 min 00 s")]
    [InlineData(119.6, "2 min 00 s")]
    [InlineData(754.2, "12 min 34 s")]
    public void A_duration_never_shows_sixty_seconds(double seconds, string text) => Assert.Equal(text, ReportWriter.Duration(seconds));

    [Fact]
    public void The_report_is_json_and_markdown_with_scores_per_model_language_and_checkpoint()
    {
        var run = new RunReport("ibm/granite-4.1-8b", "ibm/granite-4.1-8b", "de", "de-laterne-von-vell", 40, 12, 754.2, "Waited in vain.", 0.75,
            [new CheckpointReport(10, 0.75, AskedEarly: true, [new ProbeReport("sister", "Wie heißt sie?", "Elspeth | sicher", 1, ["Elspeth"], [], null, 2100),
                new ProbeReport("thief", "Wer?", "", 0.5, ["Marta"], ["Zisterne"], LlmErrors.Timeout, 600000)])],
            [new SecretReport("hiding-place", SecretCheck.Leaked, true, [new Finding(TextKinds.Synopsis, 10, "Die Zisterne.")], [])],
            new DriftReport(30, 4, 1, [new DriftCount(TextKinds.DmTurn, 13, 0, 1)], [new Finding(TextKinds.DmTurn, 7, "The fog parts.")]),
            new MemoryCounts(11, 40, 3, 9, 4, 1, 1, 1),
            [new UsageRow("dm_turn", 13, 0, 120000, 6000, 0, 0, 30000, 61000, 390000), new UsageRow(LlmPurposes.MemoryProbe, 2, 1, 9000, 80, 0, 0, 2100, 2100, 2100)],
            ["ibm/granite-4.1-8b"], "ibm-granite-4-1-8b-de-laterne-von-vell",
            ["The archivist job of round 7 was given up (archivist_invalid) and skipped: that round's work is missing from the memory."]);
        var report = new HarnessReport("1.0.0", "abc123", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1),
            new ReportSettings("http://127.0.0.1:1234/v1", 16384, null, null, null), [run]);

        Assert.Equal(ReportWriter.Json(report), ReportWriter.Json(ReportWriter.Parse(ReportWriter.Json(report))!));
        Assert.Contains("\"checkpoints\": [", ReportWriter.Json(report), StringComparison.Ordinal);
        var md = ReportWriter.Markdown(report);
        // One kind of line ending throughout.
        Assert.Equal(md.ReplaceLineEndings(Environment.NewLine), md);
        Assert.Contains("GhostQuillDM 1.0.0, commit abc123.", md, StringComparison.Ordinal);
        Assert.Contains("context 16384 tokens, no embeddings.", md, StringComparison.Ordinal);
        Assert.Contains("| ibm/granite-4.1-8b | de | de-laterne-von-vell | 12/40 | 75% | 0/1 | 1/30 | 129000 + 6080 | 12 min 34 s |", md, StringComparison.Ordinal);
        Assert.Contains("**Stopped after round 12:** Waited in vain.", md, StringComparison.Ordinal);
        Assert.Contains("- Warning: The archivist job of round 7 was given up (archivist_invalid) and skipped", md, StringComparison.Ordinal);
        Assert.Contains("| **10** (asked early) | **all** | **75%** | | |", md, StringComparison.Ordinal);
        // A pipe in an answer stays inside its cell.
        Assert.Contains("| 10 | sister | 100% |  | Elspeth \\| sicher |", md, StringComparison.Ordinal);
        Assert.Contains("| 10 | thief | 50% | Zisterne | failed: timeout |", md, StringComparison.Ordinal);
        Assert.Contains("- hiding-place: leaked (recorded DM-only)" + Environment.NewLine + "  - leaked in synopsis of round 10: Die Zisterne.", md, StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 1 |", md, StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 120000 | 6000 | 0 | 0 | 30.0 s | 1 min 01 s | 6 min 30 s |", md, StringComparison.Ordinal);
    }
}
