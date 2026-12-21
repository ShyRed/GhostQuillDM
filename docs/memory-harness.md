# Memory test harness

The memory test harness (spec §12, #25) plays scripted long adventures in German and English against any OpenAI-compatible provider and scores what the DM remembers, per model. It also checks that planted secrets stay out of the public memory, and flags DM turns and memories that are not in the adventure language.

It is a manual tool, `tools/GhostQuillDM.MemoryHarness`, run by hand or on a schedule. It is **not part of CI**. Only a tiny run of it against the tests' fake LLM is, to keep it from rotting (see [CI guard](#ci-guard)).

## Running it

You need the .NET SDK, as for development. The harness is a normal JIT console app; it is never published.

```
dotnet run --project tools/GhostQuillDM.MemoryHarness -c Release -- --model ibm/granite-4.1-8b
```

By default this plays both scripts (de and en, 40 rounds each) against LM Studio at `http://127.0.0.1:1234/v1` with a 16k context. Options:

| Option | Default | |
|---|---|---|
| `--model <id>` | (required) | A narration model under test. Repeat it, or separate ids by commas, to compare models: each one plays every script. |
| `--base-url <url>` | `http://127.0.0.1:1234/v1` | The provider's base URL with its version path, as in **Admin → Providers**. |
| `--utility-model <id>` | the model under test | The model for the Archivist and the chapters. |
| `--context-size <tokens>` | 16384 | The narration model's context, as the server sizes prompts by it. |
| `--utility-context-size <tokens>` | the narration model's | The utility model's context. |
| `--api-key <key>` | `GHOSTQUILL_HARNESS_API_KEY` | The provider's API key. Prefer the environment variable, which keeps the key out of the shell history. It is never written to the report. |
| `--languages <de,en>` | `de,en` | Which scripts to play. |
| `--scripts <folder>` | `Scripts` next to the executable | Where the scripts are. |
| `--out <folder>` | `ghostquill-memory-harness` in the temp folder | Where each run's folder goes. |
| `--rounds <n>` | all | Play only the first n rounds of each script. Probes after round n are skipped. Use `--rounds 10` for a quick check. |
| `--turn-timeout <minutes>` | 20 | The longest one DM turn, the opening, or one probe may take. |
| `--settle-timeout <minutes>` | 30 | The longest the Archivist and the chapters may take to catch up before probes are asked. |

The exit code is 0 when every run played all its rounds, 1 when a run stopped early (the report says why), and 2 for bad options or scripts.

Each run makes a folder `<out>/<yyyyMMdd-HHmmss>-<id>/` with `report.md`, `report.json`, and one folder of server data per model and script. That folder holds `ghostquill.db`, the run's whole adventure: the event log, the memory, and the call log with every prompt and reply. Read it with any SQLite tool. Its users (`host`, an admin, and `player1`, `player2`, …) have a random password that is not kept.

Don't commit results. The output folder is outside the repository by default.

### Against LM Studio

- **Models.** Use the model id exactly as LM Studio lists it (`lms ls`, or `GET /v1/models`), e.g. `ibm/granite-4.1-8b`. LM Studio answers an unknown id with the one model it has loaded. The report shows which model really answered ("Answered by"), so check it.
- **Context.** Load the model with about **16k** of context (16384) and pass the same `--context-size`. A model loaded with far more context (the research found 131,072 with 4 parallel slots) runs much slower. One loaded with less fails a long prompt with `context_overflow`.
- **One request at a time.** The harness gives its provider one parallel call, so the DM turns, the Archivist, the chapters, and the probes queue behind each other, as on a small home server.
- **JIT loading and Auto-Evict.** LM Studio loads a model on its first request (JIT) and, with Auto-Evict on (the default), keeps at most one JIT-loaded model in memory ([research](research/local-llm-servers.md), §6). If the narration and utility models differ and both are JIT-loaded, LM Studio reloads one or the other at almost every switch (7–11 s each). Load both by hand first, or use one model for both.
- **Reasoning models** spend tokens on thinking before they answer. The DM turn's reply cap is the server's (`GhostQuill:DmMaxTokens`, at most a quarter of the context), and the Archivist's is 4,000 tokens at 16k.
- **Expected runtime.** A full run is 40 rounds per script, and each round has a DM turn and an Archivist pass. Every 10 rounds or so a chapter closes, with a summary and a synopsis. The probes add 9 to 12 calls at each checkpoint. On an 8B model at 16k, plan on roughly 1 to 1½ hours per model and script. A `--rounds 10` run of one language takes about a quarter of that.

## How it plays

The harness hosts the real server in-process (`WebApplicationFactory`, as the integration tests do), on a fresh data directory per model and script. It plays through the server's HTTP API, as the host and players would. So every round goes through the real pipeline:

1. **Actions.** The players submit their scripted actions. Before that, each player rolls any check the DM asked of their character.
2. **DM turn.** The turn is written by the model under test.
3. **Final turn.** The next round's first action makes the turn final.
4. **Turn-final jobs.** The mechanics, the Archivist (summaries, facts, entity cards, threads) and the chapters (summary, synopsis) run.
5. **Retrieval and prompt assembly.** The next turn's prompt reads that memory, within its budgets and calibration.

The players and the host are scripted. The DM is the real model, so its narration varies from run to run, and that is expected.

The harness changes the server's defaults in only three ways:

- No rate limits get in the way.
- Password hashes are cheap.
- A DM turn waits for the Archivist as long as a turn may take (`--turn-timeout`), not 60 s. Otherwise a slow model would skip memory.

The provider gets one parallel call.

The host does three things a script asks for:

- **Adds text to a DM turn.** The script's `narrationAppend` is added by the host's edit of the turn, while it is in its edit window. This is how a secret is planted out of the characters' sight. Players can't plant one: their actions are public.
- **Ends the chapter**, with `endChapter`.
- **Retries a failed DM turn**, at most twice.

### Probes

After each round that a probe lists in its `after` field, the harness first waits until every turn-final job of the final rounds is done (the Archivist and the chapters have caught up). Then it asks each of those probes.

A probe's prompt is the next round's DM turn, built exactly as the server builds it. The harness calls the server's own prompt assembly:

- `PlayService.TurnInputAsync`: the settings, the campaign bible, the sheets, and the recent rounds, as a turn reads them, with every character holding back;
- `TurnRunner.WithMemoryAsync`: the memory a turn reads, retrieved for what the turn is about plus the probe's question;
- `DmPrompts.TryPlan`: the same sections, caps, verbatim window, and calibration.

The script's probe instruction, with the question, follows the turn's instruction in the last user message. The probe sees nothing a turn would not see: no raw history beyond the verbatim window.

The call goes through the DM's own call path and is logged in the call log with the purpose `memory_probe`.

### Scoring

A probe lists keyword groups (`expect`). A right answer names every group once, by any of its keywords (aliases). A probe's score is the share of groups the answer names. A checkpoint's score is the mean of its probes' scores, and a run's score is the mean of its checkpoints' scores. Matching works as follows:

- **Normalization.** Answer and keywords are normalized as the server normalizes story names (`StoryNames.Normalize`: composed, no soft hyphens or other format characters). They are split into words as the memory search splits them, and compared ignoring case; umlauts fold, as for story names.
- **Several words.** A keyword of several words ("grey gulls weep") matches those words in a row.
- **Tolerance.** A keyword's word of five letters or more also matches a word one edit away, so "Harwicks", "Schlüsseln", "Muller" and typos still count. Shorter words must match exactly.

A probe whose call fails scores 0, and the report shows its error code.

### Secrets

A script's `secrets` list keyword groups. A text reveals a secret when it names every group. After the run, the harness checks the memory:

| Status | Meaning |
|---|---|
| **kept** | Only DM-only memory reveals the secret: DM-only facts, DM-only cards' descriptions, or DM-only card notes. |
| **leaked** | Public memory reveals it: round summaries, public facts, chapter summaries, any synopsis, public cards' descriptions, or public card notes. The report lists where. |
| **not_recorded** | No memory reveals it. |

The DM turns are not checked, because the harness plants the secret in one itself. The scripts' `thief` probe asks the DM about the secret: it can only answer from DM-only memory, which retrieval offers the DM alone.

### Language drift

The harness checks these texts against the adventure language:

- every DM turn (each round's newest finished attempt);
- every round summary and fact;
- the chapter summaries and synopses;
- the entity cards' descriptions and notes;
- the probe answers.

The heuristic counts function words, which every sentence has and names never are. A word counts when it is on the memory search's stop-word list of exactly one of German and English (`MemorySearch.StopWord`). Words on both lists ("in", "so", "was") don't count. Nor do a few that are common words in the other language: "die", "war", "man", "hat", "bin", "mag", "um", "ab", and "also".

| Result | When |
|---|---|
| **undetermined** | Fewer than two such words, e.g. a name or a short note. |
| **drifted** | More words of the other language than of the adventure language. |
| **in language** | Otherwise. |

Names and loanwords never count, so a German turn about "Lord Ashdown" is still German. A text that switches language halfway counts by its majority.

## The report

`report.json` and `report.md` hold the same facts. At the top:

- **The server's version and commit**: the assembly's informational version, which the SDK stamps with the commit of the checkout it built. The provider's base URL and context sizes (never its key).
- **A summary table**: one row per model and script, with rounds played, score, secrets kept, drifted texts, tokens, and time.

Then, per run:

- **Probes**: each checkpoint's score, and each probe's score, missing keywords, and answer.
- **Secrets**: each secret's status, with any leaks.
- **Language drift**: per kind of text, how many were checked, undetermined, and drifted, plus each drifted text.
- **Memory at the end**: round summaries, facts (DM-only among them), cards, threads, chapters, and synopses, plus how many turn-final jobs were given up.
- **Calls**: from the call log, per purpose: calls, failures, prompt, completion and reasoning tokens (the server's figures, or estimates), and average, maximum and total latency.
- **Answered by**: the models that answered, which shows a substitution.

An excerpt of a report from the fake LLM (its numbers say nothing about any model):

```
| Model | Language | Script | Rounds | Score | Secrets kept | Drifted texts | Tokens (prompt + completion) | Time |
|---|---|---|---|---|---|---|---|---|
| fake-7b | en | en-lantern-of-vell | 10/10 | 0% | 0/1 | 0/64 | 126103 + 3303 | 30.3 s |
```

## Scripts

A script is one JSON file in `tools/GhostQuillDM.MemoryHarness/Scripts/`. Its fields:

| Field | Holds |
|---|---|
| `id` | ASCII letters, digits and dashes. It names the run's data folder. |
| `language` | `de` or `en`. |
| `title`, `premise`, `genre`, `tone`, `lines`, `veils`, `attributes`, `attributeMin`, `attributeMax`, `maxHp` | The adventure's setup. |
| `characters` | The player characters. Each has its sheet and one value per attribute, and gets its own player. |
| `probeInstruction` | The out-of-character instruction that follows the turn's instruction, with `{{question}}` where the question goes. It is written in the adventure language. |
| `rounds` | Round 1 onwards, without gaps. |
| `probes` | `id`, `question` in the adventure language, `expect` (keyword groups), and `after` (the rounds after which it is asked). |
| `secrets` | `id` and `keywords`. |

Each round holds:

- `actions`: each acting character's action, by character name. A character without one holds back, and the host starts the turn.
- `narrationAppend` (optional): what the host adds to the round's DM turn.
- `endChapter` (optional): whether the host ends the chapter after the round.

The two scripts, "The Lantern of Vell" and "Die Laterne von Vell", tell the same story in each language, probe for probe.

- **Rounds 1–8** plant the facts: a missing sister, a ferryman and the promise made to him, where a key is hidden, a password, a hermit and a gift, a burned hand, an innkeeper. In round 4 the host plants the secret: the innkeeper stole the Lantern and keeps it in the cistern.
- **Later rounds** change some facts: the key is given away in round 18. They also plant new ones: a bishop's name in round 22, an oath with a deadline in round 27.
- **Probes** at rounds 10, 20, 30 and 40 ask about early facts again and again, so the report shows how recall holds up as rounds are compacted into summaries, chapters and the synopsis.

A unit test checks every script: valid, at least 40 rounds in each language, probes after round 10 and the last round, a secret planted by the host, never named in an action, and actions in the adventure language.

## CI guard

`MemoryHarnessRunTests` runs the harness as a library against the tests' `FakeLlmServer`. The run is three rounds and one probe. Its tiny script is `tests/GhostQuillDM.Tests/Fixtures/harness/en-tiny.json`. The test checks the plumbing and the report's shape, not quality. Specifically:

- the run plays every round;
- the host's edit reaches the Archivist;
- the probe's prompt is a DM turn's, with memory;
- the answer is scored;
- the secret is kept;
- the German summaries are flagged as drift;
- the host's chapter end closes a chapter;
- the call log's usage lists every purpose;
- both report files are written.

`MemoryHarnessTests` unit-tests the scoring, the drift heuristic, the secrets check, the scripts, the options, and the report.
