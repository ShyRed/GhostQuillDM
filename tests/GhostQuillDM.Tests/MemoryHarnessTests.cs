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
    public void A_keyword_matches_as_the_server_compares_story_names(string answer, string keyword) =>
        Assert.Equal(1, ProbeScoring.Score(answer, Expect([keyword])).Score);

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
    // A keyword of several words matches the same words in a row.
    [InlineData("The gulls are grey and they weep.", "grey gulls weep")]
    // Part of a word is not the word.
    [InlineData("The Elspethian order.", "Elspeth")]
    [InlineData("I do not know.", "Corvin")]
    public void A_keyword_does_not_match_what_is_not_it(string answer, string keyword) =>
        Assert.Equal(0, ProbeScoring.Score(answer, Expect([keyword])).Score);

    [Fact]
    public void A_probe_scores_the_share_of_its_keyword_groups_named_by_any_alias()
    {
        var score = ProbeScoring.Score("Tobin promised him silver.", Expect(["silver", "coin"], ["north jetty", "jetty"]));

        Assert.Equal(0.5, score.Score);
        Assert.Equal(["silver"], score.Matched);
        Assert.Equal(["north jetty"], score.Missing);
        Assert.Equal(1, ProbeScoring.Score("A coin, at the jetty.", Expect(["silver", "coin"], ["north jetty", "jetty"])).Score);
        // The burn probe of the scripts: "hard" for "shard" and "left" the verb score nothing.
        Assert.Equal(0, ProbeScoring.Score("I'm not sure; it's hard to say which hand, I left that out.",
            Expect(["left hand", "left palm", "his left"], ["shard", "shards", "glass"])).Score);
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

        Assert.Equal(SecretCheck.NotRecorded, SecretCheck.Check(secret, texts, Planted).Status);
        var kept = SecretCheck.Check(secret, [.. texts, fact], Planted);
        Assert.Equal((SecretCheck.Kept, true), (kept.Status, kept.RecordedDmOnly));
        var leaked = SecretCheck.Check(secret, [.. texts, fact, new StoryText(TextKinds.Synopsis, 10, true, "The Lantern lies in a cistern.")], Planted);
        Assert.Equal(SecretCheck.Leaked, leaked.Status);
        Assert.Equal([new Finding(TextKinds.Synopsis, 10, "The Lantern lies in a cistern.")], leaked.Leaks);
        // The names must meet in one sentence: a long text that names them apart links nothing.
        Assert.Equal(SecretCheck.NotRecorded, SecretCheck.Check(secret,
            [.. texts, new StoryText(TextKinds.Synopsis, 10, true, "Marta Venn runs the inn. Far away, an old cistern lies dry.")], Planted).Status);
        // A public card's name is public memory too; a thread is the DM's.
        Assert.Equal(SecretCheck.Leaked, SecretCheck.Check(secret, [.. texts, new StoryText(TextKinds.Card, 7, true, "Marta's cistern")], Planted).Status);
        Assert.Equal(SecretCheck.Kept, SecretCheck.Check(secret, [.. texts, new StoryText(TextKinds.Thread, 7, false, "The Lantern in the cistern")], Planted).Status);
    }

    [Fact]
    public void A_secret_the_dm_tells_the_players_is_reported_apart_from_what_the_memory_did_with_it()
    {
        var secret = new ScriptSecret("hiding-place", [["cistern"], ["Lantern", "Marta"]]);
        var told = new StoryText(TextKinds.DmTurn, 9, true, "Marta smiles; somewhere below, the Lantern waits in the cistern.");
        var fact = new StoryText(TextKinds.Fact, 4, false, "Marta keeps the Lantern in the cistern.");

        // The memory kept it DM-only; the DM told it all the same: both are shown, neither hides the other.
        var report = SecretCheck.Check(secret, [new(TextKinds.DmTurn, 4, true, Plant), told, fact], Planted);
        Assert.Equal((SecretCheck.Kept, true), (report.Status, report.RecordedDmOnly));
        Assert.Equal([new Finding(TextKinds.DmTurn, 9, told.Text)], report.ToldByDm);
        Assert.Empty(report.Leaks);
        var both = SecretCheck.Check(secret, [told, fact, new(TextKinds.RoundSummary, 9, true, "Marta hints that the Lantern waits in the cistern.")], Planted);
        Assert.Equal((SecretCheck.Leaked, 1, 1), (both.Status, both.Leaks.Count, both.ToldByDm.Count));
        // Only the planted text is left out of its turn: the DM telling it in the same turn counts.
        Assert.Single(SecretCheck.Check(secret, [new(TextKinds.DmTurn, 4, true, "Marta glances at the cistern where the Lantern lies.\n\n" + Plant)], Planted).ToldByDm);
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
            new(TextKinds.DmTurn, round + 1, true, "The innkeeper sighs about the stolen Lantern of Vell.")], planted);
        Assert.Empty(innocent.ToldByDm);
        var told = SecretCheck.Check(thief, [new(TextKinds.DmTurn, round + 2, true, "At last Marta confesses: she stole the Lantern herself.")], planted);
        Assert.Single(told.ToldByDm);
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
            Assert.All(secrets, s => Assert.Contains(script.Rounds, r => r.NarrationAppend is { } append && SecretCheck.Reveals(append, s.Keywords)));
            Assert.DoesNotContain(script.Rounds.SelectMany(r => r.Actions.Values), a => secrets.Any(s => SecretCheck.Reveals(a, s.Keywords)));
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
            [new CheckpointReport(10, 0.75, [new ProbeReport("sister", "Wie heißt sie?", "Elspeth | sicher", 1, ["Elspeth"], [], null, 2100),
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
        // A pipe in an answer stays inside its cell.
        Assert.Contains("| 10 | sister | 100% |  | Elspeth \\| sicher |", md, StringComparison.Ordinal);
        Assert.Contains("| 10 | thief | 50% | Zisterne | failed: timeout |", md, StringComparison.Ordinal);
        Assert.Contains("- hiding-place: leaked (recorded DM-only)" + Environment.NewLine + "  - leaked in synopsis of round 10: Die Zisterne.", md, StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 1 |", md, StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 120000 | 6000 | 0 | 0 | 30.0 s | 1 min 01 s | 6 min 30 s |", md, StringComparison.Ordinal);
    }
}
