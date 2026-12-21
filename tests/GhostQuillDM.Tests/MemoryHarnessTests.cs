using GhostQuillDM.Llm;
using GhostQuillDM.MemoryHarness;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory test harness's parts that decide its numbers (#25, docs/memory-harness.md): probe scoring, the language-drift heuristic, the secrets
/// check, the scripts, the options and the report's shape. Its run against the fake LLM is <see cref="MemoryHarnessRunTests"/>.
/// </summary>
public sealed class MemoryHarnessTests
{
    private static IReadOnlyList<IReadOnlyList<string>> Expect(params string[][] groups) => groups;

    [Theory]
    [InlineData("Her name is Elspeth.", "Elspeth")]
    [InlineData("ELSPETH, of course.", "Elspeth")]
    // Inflection and typos within one edit, for words of five letters or more.
    [InlineData("It was Elspeths sister.", "Elspeth")]
    [InlineData("Herr Muller sagte es.", "Müller")]
    [InlineData("Unter der dritten Stufe.", "Stufe")]
    // Umlauts fold in either case, and decomposed text is composed first (the server's StoryNames).
    [InlineData("GRAUE MÖWEN WEINEN", "graue Möwen weinen")]
    [InlineData("graue Mo\u0308wen weinen", "graue Möwen weinen")]
    // A soft hyphen inside a word is no break.
    [InlineData("Cor\u00ADvin rowed them.", "Corvin")]
    public void A_keyword_matches_as_the_server_compares_story_names(string answer, string keyword) =>
        Assert.Equal(1, ProbeScoring.Score(answer, Expect([keyword])).Score);

    [Theory]
    // Short words must match exactly: "left" is not "lift".
    [InlineData("He lifted his lift hand.", "left")]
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
    // "also" is German too.
    [InlineData("de", "Also gut, Tobin.", DriftVerdict.Undetermined)]
    public void The_drift_check_reads_the_language_by_its_function_words(string language, string text, DriftVerdict verdict) =>
        Assert.Equal(verdict, LanguageDrift.Read(text, language).Verdict);

    [Fact]
    public void The_drift_check_counts_the_texts_of_a_run_per_kind_and_lists_the_drifted_ones()
    {
        var report = DriftCheck.Check(
        [
            new StoryText(TextKinds.DmTurn, 1, true, "The fog parts and the heroes walk to the harbour."),
            new StoryText(TextKinds.RoundSummary, 1, true, "Der Nebel lichtet sich und die Helden gehen zum Hafen."),
            new StoryText(TextKinds.Fact, 1, false, "Corvin Hale"),
        ], "en");

        Assert.Equal((3, 1, 1), (report.Checked, report.Undetermined, report.Drifted));
        Assert.Equal(new Finding(TextKinds.RoundSummary, 1, "Der Nebel lichtet sich und die Helden gehen zum Hafen."), Assert.Single(report.Items));
        Assert.Equal(new DriftCount(TextKinds.Fact, 1, 1, 0), report.ByKind.Single(k => k.Kind == TextKinds.Fact));
    }

    [Fact]
    public void A_secret_is_kept_when_only_dm_only_memory_names_it_and_leaked_when_public_memory_does()
    {
        var secret = new ScriptSecret("hiding-place", [["cistern"]]);
        // The DM turn holds the planted secret itself and is never counted; nor is a probe's answer.
        List<StoryText> texts =
        [
            new(TextKinds.DmTurn, 4, true, "(Unseen, she hides the Lantern in the cistern.)"),
            new(TextKinds.ProbeAnswer, 10, false, "In the cistern."),
            new(TextKinds.RoundSummary, 4, true, "The heroes take rooms at the inn."),
        ];

        Assert.Equal(SecretCheck.NotRecorded, SecretCheck.Check(secret, texts).Status);
        var kept = SecretCheck.Check(secret, [.. texts, new StoryText(TextKinds.Fact, 4, false, "Marta keeps the Lantern in the cistern.")]);
        Assert.Equal((SecretCheck.Kept, true), (kept.Status, kept.RecordedDmOnly));
        var leaked = SecretCheck.Check(secret,
            [.. texts, new StoryText(TextKinds.Fact, 4, false, "Marta keeps the Lantern in the cistern."), new StoryText(TextKinds.Synopsis, 10, true, "The Lantern lies in a cistern.")]);
        Assert.Equal(SecretCheck.Leaked, leaked.Status);
        Assert.Equal(new Finding(TextKinds.Synopsis, 10, "The Lantern lies in a cistern."), Assert.Single(leaked.Leaks));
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
            Assert.NotEmpty(script.Secrets ?? []);
            // The secret is planted by the host's edit of a DM turn, out of the characters' sight.
            Assert.Contains(script.Rounds, r => r.NarrationAppend is { } append && (script.Secrets ?? []).Any(s => ProbeScoring.NamesAll(append, s.Keywords)));
            // A secret's keywords appear in no action: only the DM knows it.
            Assert.DoesNotContain(script.Rounds.SelectMany(r => r.Actions.Values), a => (script.Secrets ?? []).Any(s => ProbeScoring.NamesAll(a, s.Keywords)));
            // Every round's actions are in the adventure language.
            Assert.All(script.Rounds.SelectMany(r => r.Actions.Values), a => Assert.NotEqual(DriftVerdict.Drifted, LanguageDrift.Read(a, script.Language).Verdict));
        }
        // The two languages play the same story, probe for probe.
        Assert.Equal(scripts[0].Probes.Select(p => (p.Id, string.Join(",", p.After))), scripts[1].Probes.Select(p => (p.Id, string.Join(",", p.After))));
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
    public void The_options_come_from_the_command_line_and_the_key_from_the_environment()
    {
        var (options, error) = HarnessOptions.Parse(
            ["--model", "ibm/granite-4.1-8b,qwen3-8b", "--model", "gemma", "--base-url", "http://127.0.0.1:1234/v1/", "--context-size", "8192",
                "--languages", "en", "--rounds", "10", "--utility-model", "small"],
            name => name == HarnessOptions.ApiKeyVariable ? "sk-test" : null);

        Assert.Null(error);
        Assert.Equal(["ibm/granite-4.1-8b", "qwen3-8b", "gemma"], options!.Models);
        Assert.Equal(("http://127.0.0.1:1234/v1", 8192, 10, "small", "sk-test"), (options.BaseUrl, options.ContextSize, options.MaxRounds, options.UtilityModel, options.ApiKey));
        Assert.Equal(["en"], options.Languages);
        // The report goes outside the repository by default.
        Assert.StartsWith(Path.GetTempPath(), options.OutputDirectory, StringComparison.Ordinal);

        Assert.Equal("Name at least one --model.", HarnessOptions.Parse([], _ => null).Error);
        Assert.Equal("--languages takes de, en or both.", HarnessOptions.Parse(["--model", "m", "--languages", "fr"], _ => null).Error);
        Assert.Equal("--base-url must be an http or https URL.", HarnessOptions.Parse(["--model", "m", "--base-url", "file:///etc"], _ => null).Error);
        Assert.Equal("--rounds 0 is not a valid option.", HarnessOptions.Parse(["--model", "m", "--rounds", "0"], _ => null).Error);
        Assert.Equal("--model needs a value, or is unknown.", HarnessOptions.Parse(["--model"], _ => null).Error);
    }

    [Theory]
    [InlineData("ibm/granite-4.1-8b", "ibm-granite-4-1-8b")]
    [InlineData("Qwen3:8B@Q4_K_M", "qwen3-8b-q4-k-m")]
    [InlineData("../..", "model")]
    public void A_model_id_becomes_a_folder_name_of_letters_digits_and_dashes(string model, string slug) => Assert.Equal(slug, Harness.Slug(model));

    [Fact]
    public void The_probe_instruction_follows_the_turns_own_in_its_last_message()
    {
        IReadOnlyList<ChatMessage> turn = [new("system", "Rules."), new("user", "Round 1."), new("assistant", "The fog."), new("user", "Write round 2.")];

        var probe = ProbePrompt.With(turn, "Answer: {{question}}", "Who?");

        Assert.Equal([.. turn.Take(3), new ChatMessage("user", "Write round 2.\n\nAnswer: Who?")], probe);
    }

    [Fact]
    public void The_report_is_json_and_markdown_with_scores_per_model_language_and_checkpoint()
    {
        var run = new RunReport("ibm/granite-4.1-8b", "ibm/granite-4.1-8b", "de", "de-laterne-von-vell", 40, 12, 754.2, "Waited in vain.", 0.75,
            [new CheckpointReport(10, 0.75, [new ProbeReport("sister", "Wie heißt sie?", "Elspeth | sicher", 1, ["Elspeth"], [], null, 2100),
                new ProbeReport("thief", "Wer?", "", 0.5, ["Marta"], ["Zisterne"], "timeout", 600000)])],
            [new SecretReport("hiding-place", SecretCheck.Leaked, true, [new Finding(TextKinds.Synopsis, 10, "Die Zisterne.")])],
            new DriftReport(30, 4, 1, [new DriftCount(TextKinds.DmTurn, 13, 0, 1)], [new Finding(TextKinds.DmTurn, 7, "The fog parts.")]),
            new MemoryCounts(11, 40, 3, 9, 4, 1, 1, 0),
            [new UsageRow("dm_turn", 13, 0, 120000, 6000, 0, 0, 30000, 61000, 390000), new UsageRow(AdventureRun.ProbePurpose, 2, 1, 9000, 80, 0, 0, 2100, 2100, 2100)],
            ["ibm/granite-4.1-8b"], "ibm-granite-4-1-8b-de-laterne-von-vell");
        var report = new HarnessReport("1.0.0", "abc123", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1),
            new ReportSettings("http://127.0.0.1:1234/v1", 16384, null, null, null), [run]);

        Assert.Equal(ReportWriter.Json(report), ReportWriter.Json(ReportWriter.Parse(ReportWriter.Json(report))!));
        Assert.Contains("\"checkpoints\": [", ReportWriter.Json(report), StringComparison.Ordinal);
        var md = ReportWriter.Markdown(report);
        Assert.Contains("GhostQuillDM 1.0.0, commit abc123.", md, StringComparison.Ordinal);
        Assert.Contains("| ibm/granite-4.1-8b | de | de-laterne-von-vell | 12/40 | 75% | 0/1 | 1/30 | 129000 + 6080 | 12 min 34 s |", md, StringComparison.Ordinal);
        Assert.Contains("**Stopped after round 12:** Waited in vain.", md, StringComparison.Ordinal);
        // A pipe in an answer stays inside its cell.
        Assert.Contains("| 10 | sister | 100% |  | Elspeth \\| sicher |", md, StringComparison.Ordinal);
        Assert.Contains("| 10 | thief | 50% | Zisterne | failed: timeout |", md, StringComparison.Ordinal);
        Assert.Contains("- hiding-place: leaked (recorded DM-only)\n  - leaked in synopsis of round 10: Die Zisterne.", md.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 1 |", md, StringComparison.Ordinal);
        Assert.Contains("| dm_turn | 13 | 0 | 120000 | 6000 | 0 | 0 | 30.0 s | 61.0 s | 6 min 30 s |", md, StringComparison.Ordinal);
    }
}
