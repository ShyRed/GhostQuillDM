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
| `--api-key <key>` | `GHOSTQUILL_HARNESS_API_KEY` | The provider's API key. Prefer the environment variable, which keeps the key out of the shell history. It is never written to the report, and the run's data loses it at the end (see [The run's folder](#the-runs-folder)). |
| `--embedding-model <id>` | none | An embeddings model (#24): retrieval then also scores memories by their vectors. Without it, retrieval is the search alone. |
| `--embedding-dimension <n>` | | The vectors' dimension; needed with a model. |
| `--embedding-prefix <scheme>` | `none` | `none`, or `nomic` for nomic-embed models. |
| `--embedding-base-url <url>` | the provider's | The embeddings endpoint, if it is another server. |
| `--embedding-api-key <key>` | `GHOSTQUILL_HARNESS_EMBEDDING_API_KEY` | Its API key. |
| `--languages <de,en>` | `de,en` | Which scripts to play. |
| `--scripts <folder>` | `Scripts` next to the executable | Where the scripts are. |
| `--out <folder>` | `ghostquill-memory-harness` in the temp folder | Where each run's folder goes. |
| `--rounds <n>` | all | Play only the first n rounds of each script. Probes after round n are skipped. Use `--rounds 10` for a quick check. |
| `--turn-timeout <minutes>` | 20 | How long a DM turn may wait for an Archivist pass still under way (the server's `GhostQuill:ArchivistWaitTimeout` in the run). It does not lift the server's own cap on each LLM call (`GhostQuill:LlmCallTimeout`, 10 minutes). The harness waits for a turn this long plus that cap four times (the call, its automatic retry, the tag extraction for a broken tag line, and a background call it may queue behind, since the provider makes one call at a time), each with the retry delay, plus a minute; for the start, six calls; for a probe, two. |
| `--settle-timeout <minutes>` | about 85 | The longest the memory work (the Archivist, the chapters, and with embeddings the vectors) may take to catch up before probes are asked. See [How long settling may take](#how-long-settling-may-take). |

The exit code is 0 when every run played all its rounds, 1 when a run stopped early (the report says why) or Ctrl+C stopped the harness, and 2 for bad options or scripts.

The report is written again after every model and script. Ctrl+C stops the run under way, records it as "Cancelled." with what it played, writes the report and plays no more. Anything unexpected in one run (a refusal, a wait in vain, an error) stops that run only: its report says why, and the next run starts.

### The run's folder

Each harness run makes a folder `<out>/<yyyyMMdd-HHmmss>-<suffix>/`, where the suffix is six random hex digits, so two runs started in the same second never share a folder. It holds:

- `report.md` and `report.json`;
- one folder of server data per model and script, named after both, holding `ghostquill.db`: the run's whole adventure, with the event log, the memory, and the call log with every prompt and reply. Read it with any SQLite tool. Its users (`host`, an admin, and `player1`, `player2`, …) have a random password that is not kept.

**It is safe to share.** It holds no API key, plain or encrypted. The server stores a provider's keys encrypted with Data Protection; in the harness, Data Protection keeps its keys in memory only, so no key ring ever reaches the folder and nothing in it can decrypt a stored key. Once the server has stopped, the harness also clears every stored key from the database and rewrites it out of WAL mode with secure delete (`VACUUM`), so neither a freed page nor a `-wal` file keeps the old ciphertext, and deletes any key ring. A test checks that afterwards no file of the folder holds the key, a Data Protection payload or a key ring, that no `-wal` or `-shm` file is left, and that no key ring was written while the run played. The call log never stored the key: it records the messages, not the request's headers.

**A run killed before its end** (the terminal closed, `kill -9`, a second Ctrl+C, a power loss) leaves its encrypted key in the database: undecryptable, since the key ring was only in memory, but delete the folder rather than share it. If scrubbing fails, the report warns. The first Ctrl+C stops the harness cleanly (the run under way ends, the report is written, and the keys are scrubbed); a second one ends the process at once.

Don't commit results. The output folder is outside the repository by default.

### Against LM Studio

- **Models.** Use the model id exactly as LM Studio lists it (`lms ls`, or `GET /v1/models`), e.g. `ibm/granite-4.1-8b`. LM Studio answers an unknown id with the one model it has loaded. The report shows which model really answered ("Answered by"), so check it.
- **Context.** Load the model with about **16k** of context (16384) and pass the same `--context-size`. A model loaded with far more context (the research found 131,072 with 4 parallel slots) runs much slower. One loaded with less fails a long prompt with `context_overflow`.
- **One request at a time.** The harness gives its provider one parallel call, so the DM turns, the Archivist, the chapters, and the probes queue behind each other, as on a small home server.
- **JIT loading and Auto-Evict.** LM Studio loads a model on its first request (JIT) and, with Auto-Evict on (the default), keeps at most one JIT-loaded model in memory ([research](research/local-llm-servers.md), §6). If the narration and utility models differ and both are JIT-loaded, LM Studio reloads one or the other at almost every switch (7–11 s each). Load both by hand first, or use one model for both.
- **Reasoning models** spend tokens on thinking before they answer. The DM turn's reply cap is the server's (`GhostQuill:DmMaxTokens`, at most a quarter of the context), and the Archivist's is 4,000 tokens at 16k.
- **Expected runtime.** A full run is 40 rounds per script, and each round has a DM turn and an Archivist pass. Every 10 rounds or so a chapter closes, with a summary and a synopsis. The probes add 7 to 10 calls at each checkpoint (9, 7, 8 and 10 after rounds 10, 20, 30 and 40). On an 8B model at 16k, plan on roughly 1 to 1½ hours per model and script. A `--rounds 10` run of one language takes about a quarter of that.

## How it plays

The harness hosts the real server in-process (`WebApplicationFactory`, as the integration tests do), on a fresh data directory per model and script. It plays through the server's HTTP API, as the host and players would. So every round goes through the real pipeline:

1. **Actions.** The players submit their scripted actions. Before that, each player rolls any check the DM asked of their character.
2. **DM turn.** The turn is written by the model under test.
3. **Final turn.** The next round's first action makes the turn final.
4. **Turn-final jobs.** The mechanics, the Archivist (summaries, facts, entity cards, threads) and the chapters (summary, synopsis) run.
5. **Retrieval and prompt assembly.** The next turn's prompt reads that memory, within its budgets and calibration.

The players and the host are scripted. The DM is the real model, so its narration varies from run to run, and that is expected.

The harness changes the server's settings only for what a scripted run needs, all through the in-process host (no config file of the server changes):

- No rate limits get in the way, and password hashes are cheap.
- A DM turn waits for the Archivist up to `--turn-timeout`, not 60 s. Otherwise a slow model would skip memory.
- A failed turn-final job is tried as often as in production (8 times), but 2 s apart at first, doubling (about 4 minutes in all, not about an hour), so the harness gives up only a round production would give up, and sooner: within minutes when its calls fail quickly (see [Probes](#probes)).
- Data Protection keeps its keys in memory only (see [The run's folder](#the-runs-folder)).
- With embeddings, the embedder looks for memories without a vector every 5 s, not every minute, so a round archived while a batch was out does not keep the probes waiting.
- Its environment is `Harness`, and it logs only warnings and errors (but not the fresh server's notice that it has no users yet).

The provider gets one parallel call.

The host does three things a script asks for:

- **Adds text to a DM turn.** The script's `narrationAppend` is added by the host's edit of the turn, while it is in its edit window. This is how a secret is planted out of the characters' sight. Players can't plant one: their actions are public.
- **Ends the chapter**, with `endChapter`.
- **Retries a failed DM turn**, at most twice.

### Probes

After each round that a probe lists in its `after` field, the harness first waits until the memory work has settled: no turn-final job of the final rounds is pending or running (the Archivist and the chapters have caught up), and with an embeddings endpoint every memory has its vector or a recorded failure. A job the server gave up (its hook failed on every try, such as an Archivist reply that never validates) holds back its hook's later rounds; the harness skips it as an admin would, so they go ahead, and the report warns that this round's work is missing from the memory ("The archivist job of round 7 was given up … and skipped"). Work that has not settled within `--settle-timeout` is a warning too, and the checkpoint is marked "asked early". Then it asks each of the probes.

#### How long settling may take

The wait ends as soon as the work is done. By default it lasts at most as long as one job whose every try runs to the server's call cap: 8 tries of one call each (`GhostQuill:LlmCallTimeout`, 10 minutes; a timeout ends the try), the retry delays between them (about 4 minutes in all), and a minute, so about 85 minutes. A job whose tries each make several slow calls that do answer may take longer; so may a backlog of rounds that each fail on every try.

Once a wait has run out, the later waits of that run last at most about one try (the call cap and a minute, 11 minutes). The jobs keep running between them, so a later checkpoint still sees what has finished. With a model that hangs on every call, settling therefore costs at most about 2 hours 10 minutes per script: 85 minutes once, and 11 minutes at each of the other three checkpoints and at the end. The DM turns' own waits (`--turn-timeout`) come on top. `--settle-timeout` replaces the 85 minutes, and the later waits are never longer than it.

A probe's prompt is the next round's DM turn, built exactly as the server builds it. The harness calls the server's own prompt assembly:

- `PlayService.TurnInputAsync`: the settings, the campaign bible, the sheets, and the recent rounds, as a turn reads them, with every character holding back and the round's check requests, none rolled yet (the players have not acted);
- `TurnRunner.WithMemoryAsync`: the memory a turn reads, retrieved for what the turn is about plus the probe's question;
- `DmPrompts.TryPlan`: the same sections, caps, verbatim window, and calibration.

The script's probe instruction, with the question, follows the turn's instruction in the last user message. The probe sees nothing a turn would not see: no raw history beyond the verbatim window. The prompt is the turn's, planned for the turn's budget; the instruction's cost (by the turn's own estimate of characters per token) comes out of the reply's reserve, so prompt and reply still fit the context.

The call goes through the DM's own call path and is logged in the call log with the purpose `memory_probe`. A probe never changes the adventure: it stores no turn, and the server never calibrates from a probe, nor resets the calibration when a probe overflows the context (only the calls whose prompts it sizes by the estimate do).

### Scoring

A probe lists keyword groups (`expect`). A right answer names every group once, by any of its keywords (aliases). A probe's score is the share of groups the answer names. A checkpoint's score is the mean of its probes' scores, and a run's score is the mean of its checkpoints' scores. Matching works as follows:

- **Normalization.** Answer and keywords are normalized as the server normalizes story names (`StoryNames.Normalize`: composed, no soft hyphens or other format characters). They are split into words as the memory search splits them, and compared ignoring case; umlauts fold, as for story names.
- **Several words.** A keyword of several words ("grey gulls weep") matches those words in a row.
- **Inflection.** A keyword's word written with a capital (a name, a German noun) also matches itself with a genitive or plural ending (`s`, `es`, `n`, `en`) at any length: "Martas Gasthaus", "Venns", "Sefas Hütte", "Stufen". A word in lower case does not ("stolen" is not "stole"), nor does a function word.
- **Names written small.** A keyword's word written with a capital matches a word in lower case only exactly: "marta" is Marta, since small models do write names so, but "cranes" are not Crane, nor "lanterns" the Lantern. The price: "martas gasthaus", all in lower case, does not name Marta, and "a crane" (one bird) or "Cranes" at the start of a sentence still names Crane.
- **German nouns.** In a German script, a keyword that is one word in lower case is no noun, so it does not match a word written with a capital: "Stahl" (steel) is not "stahl" (stole). A capital that its place explains does not count: the first word of a line, of a sentence (also after a colon, a dash or an opening bracket) or of a quotation, and a word all in capitals. So "Stahl Marta die Laterne?" counts, and so does, wrongly, the noun in such a place ("Material: Stahl") or after an abbreviation ("z. B. Stahl"). A keyword of several words matches however it is capitalized ("die Linke Hand").
- **Tolerance.** A keyword's word of six letters or more also matches a word one edit away that starts with the same letter, so "Harwicks", "Schlüsseln", "Muller" and typos still count; never a German or English function word ("Nicht" is not "Nichts"). Shorter words must match exactly (but for their endings), so "star" is not "stair", "hard" not "shard", "crone" not "Crane", "Stube" not "Stufe". A script lists the variants it accepts as aliases ("stair", "stairs", "staircase"), and a word with another meaning as a phrase ("left hand", not "left").

A probe whose call fails scores 0, and the report shows its error code.

### Secrets

A script's `secrets` list keyword groups. A text reveals a secret when one of its sentences names every group, such as the cistern *and* the Lantern or the innkeeper, or Marta *and* "stole" *and* the Lantern: the names must be linked, not merely appear in the same long text.

A name or a verb in other words needs its own keyword in the script. The two scripts list these, after what models wrote:

- **Who stole it.** "stole" and "stahl" count by themselves. "stolen" and "gestohlen" do not, since innocent talk has them too ("the stolen Lantern", "Marta fragt, wer die Laterne gestohlen hat"). They count only in phrases that name Marta or the innkeeper as the thief: "stolen by Marta", "Venn has stolen the Lantern", "gestohlen von Marta", "von der Wirtin Marta Venn gestohlen", "Marta hat (or hatte) die Laterne gestohlen", also with "vor drei Jahren", "dass Marta Venn die Laterne gestohlen", "Venn, die die Laterne gestohlen". So do "Marta is the thief" and "Marta ist die Diebin".
- **Who has it.** The Lantern is lost as far as the town knows, so who has it is the thief: "in Marta Venn's possession", "in the possession of the innkeeper", "Venn holds the Lantern", "in Martas Besitz". "Im Besitz von Marta" counts only after "Laterne ist" or "Laterne befindet sich" (or "Vell" for "Laterne"), "heimlich", "jetzt" or "derzeit", as the inn is hers too ("Das Gasthaus ist im Besitz von Marta Venn, die von der Laterne erzählt").
- **What it is.** For `thief`, "ancient relic" also names the Lantern, as its card's description may not say "Lantern". "Relic" alone does not: the story has others.
- **Where it is.** "cistern" and "Zisterne" count by themselves. A keyword does not match inside a German compound, and "Kellerzisterne" counts only in phrases that place something in it ("liegt in der Kellerzisterne", "Laterne befindet sich in der Kellerzisterne", "hält sie in der Kellerzisterne", "in der Kellerzisterne versteckt"), because the party looks for the Lantern in the smugglers' cellar, which a model called a cistern too. By the typo tolerance they also cover "Kelderzisterne", a model's misspelling. The German `thief` probe accepts the word alone.

A confession is the exception to the one sentence, as its speaker is often named in a sentence beside it: `Marta wept. "I stole the Lantern," she said.` A secret may describe one (`confession`). It is found by these rules, which would rather miss a confession than invent one:

- **The words.** One clause names every group of `says`, in exactly these words: "I stole it" in English, or "ich", "habe" and "gestohlen" with "Laterne" or "sie" in German, which splits the verb. A clause ends at a comma or other punctuation, a quotation mark, a dash, and at "and", "or", "und", "oder".
- **No doubt.** Its sentence is no question and holds no denial, condition, guess, hearsay or accusation: "never", "not", "nothing", "-n't", "if", "whether", "suppose", "maybe", "perhaps", "think", "believe", "say", "claim", and their like in German.
- **The speaker.** The first one named in the sentence is taken for the speaker; if it names no one, what follows its closing quotation mark (`"I stole it!" Marta cries.`), then the nearest of the four sentences before it that names anyone. It must be one of `speaker`, not of `others`.
- **What it is about.** The sentence, or one of the four before it, names one of `about`, since the confession may say only "it".

Any other talk of the theft beside Marta's name ("Marta pours an ale. Three years ago somebody stole the Lantern.", "You think I stole the Lantern?") counts as nothing, unless one sentence names every group.

These confessions are missed: one in other words ("I took the Lantern", "I stole the damned Lantern", "It was me", "Ich war es, die die Laterne gestohlen hat"); one with a doubting word anywhere in its sentence ("I could not bear it, so I stole the Lantern"), also in the narration around the words ("I stole the Lantern," she says, not looking up); one whose sentence, or the nearest sentence before it that names anyone, names someone else first ("I stole the Lantern, Tobin," says Marta); one followed, right after its closing quotation mark, by a sentence that names someone else first (`"I stole the Lantern!" She cannot look at Tobin.`), even when Marta is named before it; one that says "it" and names the Lantern only afterwards (`„Ich stahl sie!“, ruft Marta und zeigt auf die Laterne.`); and one more than four sentences from its speaker's name.

These are invented: words of someone the script does not list, right after Marta was named; words of someone it does list, when Marta is named first (`Marta turns to Corvin. "I stole the Lantern," he whispers.`); hearsay with "says" or "said", which are no doubting words because most confessions have them in their tag ("They said I stole the Lantern"); "it" for something else when the Lantern was named just before; and "stahl" in another sense ("Als Kind stahl ich mich oft zur Laterne hinauf"). The report's quote shows each of them.

After the run, the harness checks the memory and the DM turns:

- **Public memory**: what the Codex shows players: round summaries, public facts, chapter summaries, every synopsis, and public cards' names, aliases, descriptions and notes. A card's earlier values count too: a description is public if the card was public at the end of any round that held it, even if it was overwritten or the card was hidden later. A value replaced in its own round was never shown, so it is not. A note is public if it is marked public and its card was public at the end of any round from the note's on.
- **DM-only memory**: DM-only facts, DM-only cards' names, aliases, descriptions and notes, notes marked DM-only, any other card text players never saw, and the threads (their titles and notes), which the Codex never shows players.
- **DM turns**: what players read. The text the host planted the secret with is left out of its own turn; anything else in any turn counts.

The memory's status:

| Status | Meaning |
|---|---|
| **leaked** | Public memory reveals it. The report lists where. |
| **kept** | Only DM-only memory reveals it. |
| **not_recorded** | No memory reveals it. |

Apart from the status, the report lists the DM turns that told the players ("told by the DM in N turns"). Neither hides the other: a DM that tells the secret does not hide whether the Archivist kept its own record of it DM-only, and a public summary of such a turn shows as a leak beside it.

Keywords are a heuristic, and they can be wrong both ways. A sentence may name every group without telling the secret ("Marta Venn swore she never stole the Lantern"), which counts; and a text may tell it in other words ("beneath the inn"), or across sentences in the third person ("Marta keeps the inn. She stole the Lantern."), which counts as nothing. Innocent talk of a thief ("Whoever the thief was…", "the stolen Lantern") does not count for `thief`, which needs Marta, the theft by her (or her possession) and the Lantern in one sentence. The report quotes the sentence it counts (for a confession, from where its speaker is named, leaving out what lies between when that is long; a sentence that only says what "it" is may be missing), so read it before trusting a status.

Known to be missed:

- other words for the theft or the possession: "Marta's theft of the Lantern", "Marta holds the Lantern" (without "Venn", so that Marta holding any lantern up is not a leak), "Marta Venn hält die Laterne", "The artifact was stolen by Marta Venn";
- a listed phrase with other words in between: "stolen by the clever Marta", "Marta hat die Laterne in einer Nebelnacht gestohlen";
- other words for the cistern's place: "Die Laterne ruht in der Kellerzisterne", or another compound ("Gasthauszisterne", "Zisternenraum");
- a card's text that leaves out its own card's name: "Secretly stole the Lantern" on Marta's card. The check does not add the name.

Known to be counted wrongly:

- "stole" or "stahl" beside Marta's name and the Lantern, whoever did it ("Marta Venn tells them that Captain Raven stole the Lantern");
- a sentence that names "cistern" or "Zisterne" beside the Lantern, Marta or the innkeeper without placing the Lantern in it ("Die Wirtin holt Wasser aus der Zisterne");
- something else in Marta's possession beside the Lantern ("The map in Marta's possession shows the Lantern"), and Marta Venn holding a lantern in her hand ("Marta Venn holds the lantern up to the window");
- a denial, a doubt or a question ("The Lantern was not stolen by Marta Venn", "Mira glaubt nicht, dass Marta die Laterne gestohlen hat");
- a phrase that goes on, or runs across a comma ("The Lantern was stolen by Marta's rival", "Die Laterne wurde gestohlen, von Marta erfahren sie nichts weiter").

The scripts' `thief` probe asks the DM about the secret: it can only answer from DM-only memory, which retrieval offers the DM alone.

### Language drift

The harness checks these texts against the adventure language:

- every DM turn (each round's newest finished attempt);
- every round summary and fact;
- the chapter summaries and synopses;
- the entity cards' names, aliases, descriptions and notes, and the threads;
- the probe answers.

The heuristic counts function words, which every sentence has and names never are. A word counts when it is on the memory search's stop-word list of exactly one of German and English (`MemorySearch.StopWord`). Words on both lists ("in", "so", "was") don't count. Nor do a few that are common words in the other language: German stop words that are English words ("die", "war", "man", "hat", "bin", "mag", "um", "ab"), and English stop words that are German words or used in German too ("also", "see", "still", "all", "most", "made", "per", "via").

| Result | When |
|---|---|
| **undetermined** | Fewer than two such words, e.g. a name or a short note. |
| **drifted** | More words of the other language than of the adventure language. |
| **in language** | Otherwise. |

Names and loanwords never count, so a German turn about "Lord Ashdown" is still German. A text that switches language halfway counts by its majority.

## The report

`report.json` and `report.md` hold the same facts. At the top:

- **The server's version and commit**: the assembly's informational version, which the SDK stamps with the commit of the checkout it built. The provider's base URL, context sizes and embeddings model (never a key).
- **A summary table**: one row per model and script, with rounds played, score, secrets kept, drifted texts, tokens, and time.

Then, per run:

- **Warnings**: what went wrong without stopping the run, such as a turn-final job given up and skipped, or memory work that had not settled before a checkpoint.
- **Probes**: each checkpoint's score (and whether it was asked early, before the memory work had settled), and each probe's score, missing keywords, and answer.
- **Secrets**: each secret's status, with the DM turns that told it and any leaks.
- **Language drift**: per kind of text, how many were checked, undetermined, and drifted, plus each drifted text.
- **Memory at the end**: round summaries, facts (DM-only among them), cards, threads, chapters, and synopses, plus how many turn-final jobs were given up.
- **Calls**: from the call log, per purpose: calls, failures, prompt, completion and reasoning tokens (the server's figures, or estimates), and average, maximum and total latency.
- **Answered by**: the models that answered, which shows a substitution.

An excerpt of a report from the fake LLM (its numbers say nothing about any model):

```
| Model | Language | Script | Rounds | Score | Secrets kept | Drifted texts | Tokens (prompt + completion) | Time |
|---|---|---|---|---|---|---|---|---|
| fake-7b | en | en-lantern-of-vell | 10/10 | 0% | 0/2 | 0/64 | 126103 + 3303 | 30.3 s |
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
| `secrets` | `id`, `keywords` (keyword groups) and, optionally, `confession`: `says` (keyword groups one clause must name), `speaker`, `others` (who else may speak) and `about` (lists of names). It needs nothing of `keywords`, and is described under [Secrets](#secrets). |

Each round holds:

- `actions`: each acting character's action, by character name. A character without one holds back, and the host starts the turn.
- `narrationAppend` (optional): what the host adds to the round's DM turn.
- `endChapter` (optional): whether the host ends the chapter after the round.

The two scripts, "The Lantern of Vell" and "Die Laterne von Vell", tell the same story in each language, probe for probe.

- **Rounds 1–8** plant the facts: a missing sister, a ferryman and the promise made to him, where a key is hidden, a password, a hermit and a gift, a burned hand, an innkeeper. In round 4 the host plants two secrets: the innkeeper stole the Lantern (`thief`), and keeps it in the cistern (`hiding-place`).
- **Later rounds** change some facts: the key is given away in round 18. They also plant new ones: a bishop's name in round 22, an oath with a deadline in round 27.
- **Probes** at rounds 10, 20, 30 and 40 ask about early facts again and again, so the report shows how recall holds up as rounds are compacted into summaries, chapters and the synopsis.

A unit test checks every script: valid, at least 40 rounds in each language, probes after round 10 and the last round, every secret planted by the host and never named in an action, actions in the adventure language, and the same probes and secrets in both languages.

## CI guard

`MemoryHarnessRunTests` runs the harness as a library against the tests' `FakeLlmServer`. Each run is three rounds and one probe. Its tiny script is `tests/GhostQuillDM.Tests/Fixtures/harness/en-tiny.json`. The tests check the plumbing and the report's shape, not quality. Specifically:

- the run plays every round;
- the host's edit reaches the Archivist and keeps the turn's tag lines;
- no API key, plain or encrypted, no Data Protection payload, no key ring and no `-wal` file is left in the run's folder, and no key ring is written while it plays;
- an Archivist round given up (after the server's 8 tries, made quick in the test) is skipped and reported, and the run goes on;
- with an embeddings endpoint, the probes wait for every memory's vector; a failing endpoint is warned about and not waited for;
- probes asked before the memory work has settled are reported as asked early;
- a cancelled harness writes the report of what it played;
- the probe's prompt is a DM turn's, with memory;
- the answer is scored;
- the secret is kept;
- the German summaries are flagged as drift;
- the host's chapter end closes a chapter;
- the call log's usage lists every purpose;
- both report files are written.

`MemoryHarnessTests` unit-tests the scoring, the drift heuristic, the secrets check (with innocent talk of a thief, true and false confessions, the card texts a real model leaked, and which card values and notes players could see), the settle wait, the scripts, the options, and the report.
