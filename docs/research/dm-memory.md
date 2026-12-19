# DM long-term memory within a limited context window

Research notes for GhostQuillDM. Date: 2026-12-19. Scope: how an LLM Dungeon Master behind an OpenAI-compatible endpoint (possibly a local 8k–32k model) can keep durable, efficient memory over hundreds to thousands of turns, with SQLite storage, Native AOT, and German and English content.

Evidence labels used below: **[strong]** peer-reviewed or reproducible results; **[moderate]** paper with limited or synthetic evaluation, or a vendor-authored paper; **[weak]** product docs, vendor blogs, small studies, or practice with no published evaluation; **[design]** our own suggestion with no direct evidence.

---

## TL;DR recommendation

Use a **layered memory with the raw transcript as the source of truth**, plus **derived, regenerable memory** built by a **separate post-round extraction pass**. The narrator call stays plain streaming text and does not depend on tool calling.

1. **Event log (source of truth).** Every DM narration and player action is stored verbatim in SQLite with turn and round numbers. Nothing derived is ever the only copy of a fact. If a turn is edited or rerolled, everything derived from it is recomputed.
2. **Core block (always in the prompt, compact).** Adventure bible (premise, tone, rules), rolling adventure synopsis, party sheets, current scene card, open threads/quests. This is MemGPT's "working context" or Letta's memory blocks, and AI Dungeon's "Plot Essentials" plus "Story Summary". All of it lives in structured tables and is rendered to text.
3. **Entity cards (retrieved).** Structured records for NPCs, places, items, factions and quests, each with aliases and a short prose description. A card is injected when its name or alias appears in the recent turns or current actions (lorebook / Story Cards style), and optionally also on semantic similarity.
4. **Episodic memories (retrieved).** One short summary per round plus atomic "facts" extracted after each round, with an importance score and entity links. They are retrieved by a Generative-Agents-style score: recency + importance + relevance (FTS5 BM25, optionally plus embedding cosine) + an entity-overlap boost.
5. **Hierarchy.** Round summaries roll up into scene/chapter summaries, which roll up into the synopsis (recursive summarization).
6. **Post-round "Archivist" pass.** After the DM narrates (or while players are typing), one structured-output call produces: the round summary, facts with importance, entity create/update patches, thread changes, and a scene-ended flag. C# validates and applies these as JSON patches. Run it asynchronously, and make the next DM call wait for it.
7. **Retrieval works without embeddings.** FTS5 plus entity triggers is the baseline. An `/v1/embeddings` endpoint, if one is configured, adds a semantic signal. Start with brute-force cosine in C# (`TensorPrimitives.CosineSimilarity`) on BLOBs stored in SQLite, and consider sqlite-vec only if scale demands it.

**Example budget for a 16k (16,384-token) context**, ordered for prefix caching (most stable content first):

| # | Section | Tokens | Changes |
|---|---|---|---|
| 1 | System: DM role, rules, style, output language, safety | 1,000 | never |
| 2 | Adventure bible (setting, tone, house rules) | 600 | rarely |
| 3 | Adventure synopsis (hierarchical, regenerated per chapter) | 800 | per chapter |
| 4 | Party sheets (e.g. 4 PCs × ~200) | 800 | per round (small diffs) |
| 5 | Open threads / quests (top ~8) | 400 | per round |
| 6 | Older recent history: compacted round summaries | 800 | per compaction |
| 7 | Recent raw turns, verbatim (≈ last 2–4 rounds) | 5,000 | slides in chunks |
| 8 | Current scene card (location, present NPCs, situation) | 500 | per round |
| 9 | Retrieved entity cards (triggered + semantic) | 1,600 | per round |
| 10 | Retrieved memories (round summaries, facts, chapter snippets) | 1,200 | per round |
| 11 | This round's player actions + "now narrate" instruction | 700 | per round |
| 12 | Reserved for output (narration) | 1,500 | — |
| 13 | Safety margin (token estimate error, especially German) | ~1,480 | — |

Sections 1–3 are byte-stable for long stretches, so they benefit from prefix caching. Retrieved material (9–10) is placed **late**, just before the current actions. That keeps the expensive history prefix cacheable and puts the per-turn notes where models attend best (see §6). Every budget is a cap, not a reservation: unused space flows to the recent raw turns, as AI Dungeon does ([help.voyage.io](https://help.voyage.io/faq/what-goes-into-the-context-sent-to-the-ai)). For 8k, shrink the raw history to about 1–2 rounds and the retrieval caps by half. For 32k, grow the raw history first. **[design]**

---

## 1. Memory architectures (primary sources)

### MemGPT / Letta
- **What it does.** It treats the context as "main memory" made of three parts: read-only system instructions; a fixed-size, read/write **working context** that the model edits only via function calls; and a **FIFO message queue** whose first entry is a recursive summary of evicted messages. All messages also go to **recall storage** (a searchable message DB). **Archival storage** holds arbitrary text, using pgvector in their setup. At about 70% of context a "memory pressure" warning is raised. At the flush threshold, about 50% of messages are evicted and the recursive summary is regenerated from the old summary plus the evicted messages ([MemGPT paper](https://arxiv.org/html/2310.08560v2)).
- **Evidence [moderate].** On their synthetic "deep memory retrieval" task, GPT-4 accuracy rose from 32.1% to 92.5% with MemGPT, and GPT-3.5 Turbo from 38.7% to 66.9% ([paper](https://arxiv.org/html/2310.08560v2)). The paper itself reports caveats: GPT-3.5 does "significantly worse" on document QA because of weak function calling, the agent often stops paging retrieval early, and only OpenAI models were tested. **The self-editing approach depends on reliable tool calling**, which is the main risk for small local models.
- **Current Letta.** Memory blocks have `label`, `description`, `value` and a character `limit`, and are rendered into the prompt with size metadata ([Letta docs](https://docs.letta.com/guides/agents/memory-blocks)). Edit tools are `memory_insert` (append, concurrency-safe), `memory_replace` (targeted, fails if the target changed) and `memory_rethink` (full rewrite, last-writer-wins). Letta recommends a single "owner" for heavy edits, such as a background sleep-time agent ([shared memory docs](https://docs.letta.com/guides/core-concepts/memory/shared-memory/)). That page now says "We do not recommend building on memory blocks anymore". Letta has moved to git-backed "context repositories" (MemFS), where a file tree is always visible, a `system/` folder is always loaded, other files load on demand, and background "reflection" consolidates memory ([Letta Code memory docs](https://docs.letta.com/letta-code/memory/), [Letta: Our next phase](https://www.letta.com/blog/our-next-phase/)). **Takeaway for us:** keep a small always-loaded core plus an index of what exists, load details on demand, and consolidate in the background. **[weak: vendor direction, no published eval of MemFS]**
- **Sleep-time compute [moderate].** Precomputing over a context offline cut test-time compute about 5× at equal accuracy on stateful math benchmarks. Gains depend on how predictable the queries are ([Lin et al. 2025](https://arxiv.org/abs/2504.13171)). This supports doing consolidation between turns, but the benchmark is not narrative.

### Generative Agents (Park et al. 2023)
- **What it does.** It keeps a **memory stream** of natural-language observations. Retrieval score = α·recency + α·importance + α·relevance, with all α = 1 and each component min-max normalized. Recency decays exponentially (factor 0.995 per game hour since last access). Importance is an LLM rating from 1 to 10 at write time. Relevance is embedding cosine. **Reflection** fires when the summed importance of recent events exceeds 150: the agent generates 3 salient questions over the latest 100 memories and writes cited insights back into the stream ([paper](https://arxiv.org/html/2304.03442v2)).
- **Evidence [strong for believability, not for long-horizon factual recall].** In the ablation (TrueSkill), full architecture scored 29.89, no reflection 26.88, no reflection or planning 25.64, and no memory, planning or reflection 21.21, all significant ([paper](https://arxiv.org/html/2304.03442v2)). The paper reports failure modes relevant to a DM: missed retrieval, partial retrieval, embellishment/hallucination, and retrieval getting harder as memory grows.

### Recursive / hierarchical summarization
- **Wu et al. 2021.** The model summarizes small sections, then summarizes the summaries. It reached state of the art on BookSum, but matched human quality on only about 5% of books ([arXiv 2109.10862](https://arxiv.org/abs/2109.10862)). **[strong that it works; also strong evidence that summaries lose information]**
- **Wang et al. 2023, recursive dialogue memory.** Memory is updated from the previous memory plus a new segment. The authors report more consistent long-conversation responses, complementary to 8k/16k long-context and retrieval-augmented models ([arXiv 2308.15022](https://arxiv.org/abs/2308.15022)). **[moderate]**
- **MemoryBank.** Memory is reinforced or decayed by an Ebbinghaus forgetting curve, and past interactions are synthesized into a user portrait. Evaluation is qualitative plus simulated users ([arXiv 2305.10250](https://arxiv.org/abs/2305.10250)). **[weak–moderate]**
- **Think-in-Memory.** It stores the model's own conclusions ("thoughts") rather than raw history, with insert/forget/merge operations and LSH retrieval, to avoid re-reasoning inconsistently ([arXiv 2311.08719](https://arxiv.org/abs/2311.08719)). **[moderate]** The relevance for us: store *resolved facts* ("the bridge at Eldmoor is destroyed (turn 212)") rather than forcing re-derivation from prose.

### Mem0
- **What it does.** The **extraction** phase sees a stored conversation summary, the last m=10 messages and the new exchange, and emits candidate facts. The **update** phase retrieves the top s=10 similar memories, and the LLM picks **ADD / UPDATE / DELETE / NOOP** via a tool call. The graph variant (Mem0g) stores entity nodes and relation triplets in Neo4j and marks conflicting edges invalid rather than deleting them, which preserves temporal history ([paper](https://arxiv.org/html/2504.19413v1)).
- **Evidence [moderate, vendor-authored].** On LOCOMO (LLM-as-judge), full-context scored **72.9%** vs Mem0g 68.4%, Mem0 66.9% and the best RAG about 61%. Mem0 used about 7k tokens per conversation vs about 26k, with p95 latency of 1.44 s vs 17.1 s ([paper](https://arxiv.org/html/2504.19413v1)). **Full context still won on accuracy**; memory systems trade a few points for large cost and latency savings.
- **Counterpoint [weak, vendor blog].** Letta reported 74.0% on LoCoMo by having an agent search conversation history stored as plain files, outperforming specialized memory libraries ([Letta blog, as summarized in search results; page not directly retrievable](https://www.letta.com/blog/benchmarking-ai-agent-memory/)). This suggests that **keeping raw history searchable** is a strong baseline.
- **LongMemEval.** Long-context LLMs and commercial assistants show about a 30% accuracy drop on sustained-interaction memory. The proposed fixes are finer-grained storage units ("session decomposition"), keys augmented with extracted facts, and time-aware queries ([arXiv 2410.10813](https://arxiv.org/abs/2410.10813)). **[strong]** These map directly to: per-round units, fact-tagged entries, and turn-number filters.

### AI game masters / interactive fiction
- **AI Dungeon** (product docs, **[weak]**). The context is split into Required parts (AI Instructions, Plot Essentials, Author's Note, last action) and Dynamic parts: Story Cards about 25%, story history about 50% (75% without the Memory Bank), Memory Bank up to about 25%, and Story Summary up to 25%. Unused space is redistributed. Story Cards trigger when a key appears in at least the last 4 actions. Memory Bank entries are ranked by relevance to the latest action ([help.voyage.io](https://help.voyage.io/faq/what-goes-into-the-context-sent-to-the-ai)). Each "Memory" is reportedly an AI summary of about 4 actions, embedded for retrieval, and Auto Summarization maintains an editable Story Summary ([AI Dungeon on X](https://x.com/aidungeon/status/1793730176079306882?lang=en), [plot components](https://help.aidungeon.com/faq/plot-components)).
- **SillyTavern World Info / lorebooks** (**[weak]**, mature practice). Entries can be keyword-triggered (case and whole-word options, regex, AND/NOT filters), constant, or vector-triggered. Other controls: scan depth in messages, insertion position and order, a token budget (constant entries go first, and matches are dropped when the budget runs out), recursive activation, and sticky/cooldown/delay timers ([docs](https://docs.sillytavern.app/usage/core-concepts/worldinfo/)). The **Summarize** extension updates every N messages or words. Its docs warn that summaries "may omit details or hallucinate" and should be checked. They also note that "raw" summary prompts vary a lot and so waste llama.cpp prompt caching, while "classic" mode appends the instruction to the normal prompt and reuses the cache ([docs](https://docs.sillytavern.app/extensions/summarize/)).
- **NovelAI lorebook.** Key-triggered entries with a search range, insertion order, reserved tokens, token budgets and key-relative insertion ([docs](https://docs.novelai.net/en/text/lorebook/)). **KoboldAI World Info** has constant, keyword and "selective" entries (primary plus secondary keys) ([KoboldAI API docs](https://github.com/koboldai/koboldai-client/blob/main/userscripts/api_documentation.md)). Lite added whole-word matching because raw substring keys misfire ([PR #228](https://github.com/LostRuins/lite.koboldai.net/pull/228)).
- **Research on LLM GMs.**
  - *Static vs agentic GM* (2025): a Narrator agent plus a background **Archivist** agent that calls `UpdateCharacter`/`UpdateEnvironment` with JSON, persisted to a DB. It beat a single-prompt version on 8–9 of 14 player-experience constructs, but with **n=12**, GPT-4 only, and noted prompt sensitivity ([arXiv 2502.19519](https://arxiv.org/html/2502.19519v2)). **[weak]**
  - *Orchestrated Reality* (2026) keeps canonical JSON entities changed via Plan–Diff–**Validate**–Apply. It names unvalidated LLM writes as the main source of state drift. Its evaluation is only planned ([arXiv 2606.16014](https://arxiv.org/html/2606.16014v1)). **[weak]**
  - *MemGround* (2026, TRPG state tracking): memory agents helped a weaker open model a lot (Qwen3-VL-32B: 25.8 in-context vs 38.7 with A-MEM). Results for GPT-5.2 were mixed (51.5 in-context, 53.8 with A-MEM, 48.1 with Mem0) ([arXiv 2604.14158](https://arxiv.org/html/2604.14158)). **[moderate]** This suggests that external memory matters **more** for small local models.
  - *RPGBench* evaluates LLMs as RPG engines that must keep state consistent across rounds ([arXiv 2502.00595](https://arxiv.org/abs/2502.00595)).

## 2. Entity-centric memory vs free text

- **Structured records** (character sheet fields, location state, item owner, faction attitude, quest status) give deterministic rendering, budgeting, UI display and diffing. **Free-text memories** capture nuance and are what retrieval works on. Every system surveyed uses both. Lorebooks attach free text to an entity key. Mem0g adds a graph next to its text facts ([Mem0](https://arxiv.org/html/2504.19413v1)). The agentic GM stores JSON entity descriptions ([2502.19519](https://arxiv.org/html/2502.19519v2)).
- **Update strategies:**
  1. *In-loop self-editing* via tool calls (MemGPT/Letta). This is the most flexible, but it needs strong tool calling, adds latency to the player-visible turn, and degrades on weaker models ([MemGPT](https://arxiv.org/html/2310.08560v2)).
  2. *Post-turn extraction pass* (Mem0's extract→update, the Archivist agent, Letta's sleep-time owner). This keeps the narrator simple, and the pass can run off the critical path.
  3. *Validated patches* (Orchestrated Reality). C# checks that referenced entities exist, enums and fields are valid, and nothing would silently overwrite canon.
- **Recommendation [design]:** option 2 + option 3. The Archivist emits a constrained JSON document such as `{roundSummary, facts[{text, importance, entities[], visibility}], entityOps[{op: create|update|retire, id|name, fields, appendNote}], threadOps[], sceneEnded}`. It is given the current cards of the entities mentioned in that round, mirroring Mem0's step of retrieving the top similar memories before deciding the operation. Keep superseded values with turn provenance instead of deleting them, as Mem0g invalidates rather than deletes. That supports "what did we know at turn N" queries and retcons.
- **Multiplayer twist [design]:** add a `visibility` field (public / party / specific player / DM-only secret) on facts and entity notes. The DM prompt sees everything, but the UI-facing "journal" shows only what players know.

## 3. Retrieval without heavy infrastructure

- **Entity triggering (keyword/alias).** This is the cheapest, most predictable signal and the core of AI Dungeon, SillyTavern, NovelAI and KoboldAI. Use case-insensitive whole-word matching with aliases, because substring keys misfire ([Kobold Lite PR](https://github.com/LostRuins/lite.koboldai.net/pull/228)). Scan the current actions plus the last ~1–2 rounds, and add "sticky" persistence for entities present in the current scene ([SillyTavern](https://docs.sillytavern.app/usage/core-concepts/worldinfo/)).
- **SQLite FTS5 BM25.** It is built in, `bm25()` supports column weights, and `snippet()` can return excerpts ([FTS5 docs](https://www.sqlite.org/fts5.html)). Tokenizers are `unicode61` (default, `remove_diacritics 0|1|2`), `ascii`, `porter` and `trigram`. **porter is English-only, and there is no built-in German stemmer**; one would need a custom tokenizer via `xCreateTokenizer_v2` ([FTS5 docs](https://www.sqlite.org/fts5.html)). For German, use `unicode61 remove_diacritics 2` with prefix queries (`prefix='2 3'` indexes), and optionally a second `trigram` FTS table for substring matches inside compounds (e.g. "Drachen" in "Drachenhöhle"). Trigram cannot match terms shorter than 3 characters ([FTS5 docs](https://www.sqlite.org/fts5.html)). Microsoft.Data.Sqlite ships the SQLitePCLRaw `e_sqlite3` bundle by default ([MS docs](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions)). **Verify that FTS5 is compiled in with `PRAGMA compile_options;`**. This is commonly true but not confirmed from an official flag list.
- **Embeddings.** The endpoint is commonly available:
  - Ollama supports `/v1/embeddings` and `/api/embed`, which returns L2-normalized vectors ([compat docs](https://docs.ollama.com/api/openai-compatibility), [embeddings docs](https://docs.ollama.com/capabilities/embeddings)).
  - LM Studio exposes `/v1/embeddings` ([docs](https://lmstudio.ai/docs/developer/openai-compat)).
  - llama.cpp server supports embeddings with `--embeddings`, but that flag restricts the instance to embedding use with a dedicated embedding model ([server README](https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md)). So llama.cpp users typically need a **second server instance**, which means a separately configurable embedding endpoint (URL, model, dimension).
- **Multilingual models.** Embeddings must be multilingual for German/English, which also enables cross-lingual matching. Options: BGE-M3 (100+ languages, 8192 tokens, 1024 dims, MIT; [HF](https://huggingface.co/BAAI/bge-m3)), Qwen3-Embedding-0.6B (100+ languages, 32k context, 32–1024 dims via MRL, instruction-aware, Apache-2.0; [HF](https://huggingface.co/Qwen/Qwen3-Embedding-0.6B)), EmbeddingGemma (~300M, 100+ languages, 2K context; [Ollama](https://ollama.com/library/embeddinggemma)). Store the model id and dimension with every vector, and re-embed if the model changes.
- **Vector storage.**
  - *Brute-force in C#:* store float32 BLOBs in SQLite and compute cosine via `TensorPrimitives.CosineSimilarity(ReadOnlySpan<float>, ReadOnlySpan<float>)` ([MS docs](https://learn.microsoft.com/en-us/dotnet/api/system.numerics.tensors.tensorprimitives.cosinesimilarity)). Per adventure, even 20k memories × 1024 dims is about 80 MB as float32. Scanning that should take milliseconds-to-tens-of-milliseconds per query (our estimate, unmeasured). Filter by adventure first. This is AOT-friendly, with no native extension to ship.
  - *sqlite-vec:* a pure-C extension with `vec0` tables and float/int8/binary vectors. It is **pre-v1 ("expect breaking changes")** and lists no .NET binding ([repo](https://github.com/asg017/sqlite-vec)). It would need `LoadExtension` plus per-platform native binaries, so defer it.
- **Scoring [design, adapted from Generative Agents].** score = w_rec·decay(turns since last referenced) + w_imp·importance/10 + w_rel·max(norm BM25, cosine) + w_ent·(shares an entity with the current scene or actions). Normalize each term to [0,1] as Park et al. do ([paper](https://arxiv.org/html/2304.03442v2)). Then fill the budget greedily and drop near-duplicates. Allow time filters ("what happened in chapter 2") per LongMemEval's time-aware expansion ([2410.10813](https://arxiv.org/abs/2410.10813)).

## 4. Per-turn and hierarchical summaries

- **Levels:** round summary (~40–100 tokens, produced by the Archivist pass) → scene/chapter summary (~150–300 tokens, written when `sceneEnded` is set or every N rounds) → adventure synopsis (≤800 tokens, regenerated from chapter summaries). This is the Wu et al. and Wang et al. recursion ([2109.10862](https://arxiv.org/abs/2109.10862), [2308.15022](https://arxiv.org/abs/2308.15022)), and close to AI Dungeon's Memory Bank plus Story Summary.
- **Drift.** Summaries lose detail and can hallucinate. Book summaries matched human quality only about 5% of the time ([Wu et al.](https://arxiv.org/abs/2109.10862)), and SillyTavern warns to monitor summaries ([docs](https://docs.sillytavern.app/extensions/summarize/)). Mitigations **[design]**:
  - Regenerate each level from its **children** (and, if feasible, raw text), not only from the previous summary.
  - Keep atomic facts with turn provenance separately from prose.
  - Let the adventure owner edit the synopsis and cards (AI Dungeon feeds user edits back into re-summarization; [plot components](https://help.aidungeon.com/faq/plot-components)).
  - Never delete raw turns.
- **Cost.** About +1 LLM call per round (Archivist: ~3–6k input, ~300–600 output), +1 per scene end, and +1 per synopsis refresh. In a 4-player game a round is one DM call, so this roughly doubles call count but not latency. **Run it asynchronously** while players write their actions, and have the next DM call `await` the pending job. On a single local GPU, llama.cpp can serve parallel slots with continuous batching ([server README](https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md)), but concurrent jobs still compete for throughput. A per-adventure job queue plus a global concurrency limit is advisable. **[design]**
- **Compaction of raw history.** Borrow MemGPT's thresholds ([paper](https://arxiv.org/html/2310.08560v2)): when the raw-turn section exceeds its cap, drop the oldest *half* in one step and replace it with its round summaries. Dropping in chunks keeps the prompt prefix stable for several rounds (§6). **[design]**

## 5. Tool calling and structured output on OpenAI-compatible servers

- **OpenAI.** Strict Structured Outputs (`json_schema`, `strict: true`) guarantees schema adherence, while JSON mode only guarantees valid JSON. You must still handle refusals and `incomplete` responses ([guide](https://developers.openai.com/api/docs/guides/structured-outputs)).
- **Ollama.** It has `format` with a JSON schema natively and `response_format` via the OpenAI-compatible API. Its docs advise including the schema in the prompt too and using low temperature ([docs](https://docs.ollama.com/capabilities/structured-outputs)). Tools are supported on `/v1/chat/completions`, but `tool_choice` is **not** ([compat docs](https://docs.ollama.com/api/openai-compatibility)).
- **llama.cpp.** Grammar-constrained `json_schema` is available ([README](https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md)). Tool calling has native parsers for Llama 3.x, Qwen 2.5, Hermes, Mistral Nemo, GPT-OSS and others. For other models it falls back to a "Generic" handler that is less efficient. Parallel tool calls are off by default, and heavy KV-cache quantization can "substantially degrade" tool calling ([function-calling doc](https://raw.githubusercontent.com/ggml-org/llama.cpp/master/docs/function-calling.md)).
- **LM Studio.** It uses llama.cpp grammars for GGUF and Outlines for MLX, and warns that models "below 7B parameters" may not handle structured output well ([docs](https://lmstudio.ai/docs/developer/openai-compat/structured-output)).
- **vLLM.** Structured outputs are on by default (`response_format` json_schema; xgrammar/guidance backends). There are known pitfalls with reasoning parsers and tool-call boundaries ([docs](https://docs.vllm.ai/en/latest/features/structured_outputs.html)).
- **Reliability.** Constrained decoding makes the JSON *syntactically* valid. It does not make the content correct. Tool *selection* (deciding when to call) is the weaker part on small models ([MemGPT](https://arxiv.org/html/2310.08560v2); [agentic GM: prompt sensitivity, few-shot examples needed](https://arxiv.org/html/2502.19519v2)).
- **Recommendation:**
  - The narrator call needs no tools. Stream plain text in the adventure language.
  - The Archivist call uses `response_format: json_schema`. Fallback chain: json_schema → `json_object` + schema in prompt → plain prompt with schema + tolerant parse. All three end with C# validation and up to one retry with the error message.
  - Make tool use optional (a capability flag per endpoint). Later, a DM `lookup_entity`/`search_memory` tool can be added for strong models only.
  - Under AOT, generate schemas and deserialize with System.Text.Json source generation. **[design]**

## 6. Prompt layout and context budgeting

- **Position effects.** Models use information at the start and end of the context best and degrade in the middle ([Lost in the Middle](https://arxiv.org/abs/2307.03172)). **[strong]** Put stable rules first, and per-turn retrieved notes and current actions last.
- **Prefix caching.**
  - *OpenAI:* caches exact rendered prefixes of ≥1,024 tokens. Its advice is to put static content first and dynamic content last. Any change before a breakpoint invalidates everything after it ([guide](https://developers.openai.com/api/docs/guides/prompt-caching)).
  - *llama.cpp:* `cache_prompt` (default on) reuses the KV cache for the common prefix ([README](https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md)). On local hardware, re-processing 10k+ prompt tokens every turn is the dominant latency. SillyTavern explicitly recommends cache-friendly prompt shapes for llama.cpp ([Summarize docs](https://docs.sillytavern.app/extensions/summarize/)).
  - *Implications [design]:* render the core blocks deterministically (stable ordering, no timestamps); update the synopsis only at chapter boundaries; compact history in chunks rather than one turn at a time; inject retrieved cards and memories **after** the raw history as a "DM notes for this turn" system message (SillyTavern's "at depth" insertion); and run the Archivist call with the same prefix as the DM call where possible, so it reuses the cache.
- **Verbatim window.** Keep at least the last full round plus the round before it. Players expect the DM to respond to exact wording, and AI Dungeon gives raw history the largest share, about 50–75% ([help.voyage.io](https://help.voyage.io/faq/what-goes-into-the-context-sent-to-the-ai)). Mem0 used m=10 recent messages for extraction ([paper](https://arxiv.org/html/2504.19413v1)). **[weak]** There is no study on the optimal number.
- **Token counting.** Endpoints may run any tokenizer, so estimate with a conservative chars-per-token ratio. Calibrate per endpoint from the `usage.prompt_tokens` the server returns. Keep a margin, because German text plausibly costs more tokens per word than English on English-centric tokenizers (unverified; measure). **[design]**

---

## Open questions for the design

1. **Minimum model class.** Do we target ≥7–8B local models (structured output OK, tool calling shaky) or assume strong models? This decides whether DM-side tools are ever in the loop.
2. **Language scope.** Is the adventure language fixed per adventure, or can players write in different languages in the same adventure? It affects summary language, FTS tokenization and the embedding choice.
3. **Separate models/endpoints.** Narrator, Archivist (could be a smaller/cheaper model) and embeddings each need their own endpoint config? Is embeddings optional (FTS-only mode)?
4. **Edit and retcon semantics.** If a DM turn is regenerated or a player edits an action, we need event-sourced invalidation of derived summaries, facts and entity patches. How far back is undo allowed?
5. **Who curates memory?** Which roles can view or edit entity cards, synopsis and facts (adventure owner, all players, admin)? Is there a player-facing journal?
6. **Secrets and visibility.** Should the DM hold hidden information (traps, villain identity) and per-player knowledge? This needs a visibility model on facts and cards.
7. **Mechanics.** Are dice, HP and inventory deterministic in C# (structured state, LLM only narrates) or left to the LLM? This shapes the entity schema heavily.
8. **Scene boundaries.** Should the Archivist flag them, the DM end chapters explicitly, or should there be a fixed N-round cadence?
9. **Concurrency.** With one local GPU and several adventures, do we use a global job queue with priority for player-visible DM calls over background summarization?
10. **Context size discovery.** Is the context size configured per endpoint (servers rarely expose it reliably), and are the budgets in the table auto-scaled from it?
11. **Vector storage threshold.** At what adventure size, if ever, do we need sqlite-vec instead of brute force? Benchmark before deciding.
12. **Evaluation.** How will we know memory works? Consider a small regression harness: scripted long adventures with probe questions ("who owns the amulet?") in DE and EN, scored per model, similar to LongMemEval and MemGround categories.

---

## Sources

Papers
- MemGPT: https://arxiv.org/abs/2310.08560 (HTML: https://arxiv.org/html/2310.08560v2)
- Generative Agents: https://arxiv.org/abs/2304.03442 (HTML: https://arxiv.org/html/2304.03442v2)
- Recursively Summarizing Books: https://arxiv.org/abs/2109.10862
- Recursively Summarizing Enables Long-Term Dialogue Memory: https://arxiv.org/abs/2308.15022
- MemoryBank: https://arxiv.org/abs/2305.10250
- Think-in-Memory: https://arxiv.org/abs/2311.08719
- Mem0: https://arxiv.org/abs/2504.19413 (HTML: https://arxiv.org/html/2504.19413v1)
- LongMemEval: https://arxiv.org/abs/2410.10813
- Sleep-time Compute: https://arxiv.org/abs/2504.13171
- Lost in the Middle: https://arxiv.org/abs/2307.03172
- Static vs Agentic Game Master AI: https://arxiv.org/html/2502.19519v2
- RPGBench: https://arxiv.org/abs/2502.00595
- MemGround: https://arxiv.org/html/2604.14158
- Orchestrated Reality: https://arxiv.org/html/2606.16014v1

Docs and repos
- Letta memory blocks: https://docs.letta.com/guides/agents/memory-blocks
- Letta shared memory / tools: https://docs.letta.com/guides/core-concepts/memory/shared-memory/
- Letta Code memory (MemFS): https://docs.letta.com/letta-code/memory/
- Letta next phase: https://www.letta.com/blog/our-next-phase/
- Letta filesystem benchmark (not directly retrieved): https://www.letta.com/blog/benchmarking-ai-agent-memory/
- AI Dungeon context composition: https://help.voyage.io/faq/what-goes-into-the-context-sent-to-the-ai
- AI Dungeon plot components: https://help.aidungeon.com/faq/plot-components
- AI Dungeon memory system post: https://x.com/aidungeon/status/1793730176079306882?lang=en
- SillyTavern World Info: https://docs.sillytavern.app/usage/core-concepts/worldinfo/
- SillyTavern Summarize: https://docs.sillytavern.app/extensions/summarize/
- NovelAI Lorebook: https://docs.novelai.net/en/text/lorebook/
- KoboldAI userscript API (World Info fields): https://github.com/koboldai/koboldai-client/blob/main/userscripts/api_documentation.md
- KoboldAI Lite whole-word WI PR: https://github.com/LostRuins/lite.koboldai.net/pull/228
- SQLite FTS5: https://www.sqlite.org/fts5.html
- sqlite-vec: https://github.com/asg017/sqlite-vec and https://alexgarcia.xyz/sqlite-vec/features/knn.html
- Microsoft.Data.Sqlite custom SQLite versions: https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/custom-versions
- TensorPrimitives.CosineSimilarity: https://learn.microsoft.com/en-us/dotnet/api/system.numerics.tensors.tensorprimitives.cosinesimilarity
- Ollama OpenAI compatibility: https://docs.ollama.com/api/openai-compatibility
- Ollama structured outputs: https://docs.ollama.com/capabilities/structured-outputs
- Ollama embeddings: https://docs.ollama.com/capabilities/embeddings
- EmbeddingGemma: https://ollama.com/library/embeddinggemma
- llama.cpp server README: https://raw.githubusercontent.com/ggml-org/llama.cpp/master/tools/server/README.md
- llama.cpp function calling: https://raw.githubusercontent.com/ggml-org/llama.cpp/master/docs/function-calling.md
- LM Studio OpenAI compat: https://lmstudio.ai/docs/developer/openai-compat
- LM Studio structured output: https://lmstudio.ai/docs/developer/openai-compat/structured-output
- vLLM structured outputs: https://docs.vllm.ai/en/latest/features/structured_outputs.html
- OpenAI structured outputs: https://developers.openai.com/api/docs/guides/structured-outputs
- OpenAI prompt caching: https://developers.openai.com/api/docs/guides/prompt-caching
- BGE-M3: https://huggingface.co/BAAI/bge-m3
- Qwen3-Embedding-0.6B: https://huggingface.co/Qwen/Qwen3-Embedding-0.6B
