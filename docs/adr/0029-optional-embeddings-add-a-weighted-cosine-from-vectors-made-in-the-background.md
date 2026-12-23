# Optional embeddings add a weighted cosine to retrieval, from vectors made in the background and keyed by model and scheme

ADR-0011 decided that retrieval works without embeddings, and that a provider's optional embeddings endpoint adds a score computed by brute-force cosine in C# over vectors stored as BLOBs (no sqlite-vec). ADR-0026 left the `ISemanticRelevance` seam for it. #24 fills it. LM Studio was measured with nomic-embed-text-v1.5 (docs/research/local-llm-servers.md §3, §9):
- 768 dimensions, L2-normalised; `usage` always 0; `dimensions` and `encoding_format` ignored.
- Input over the loaded context (2,048 tokens) is silently cut at its end.
- The `search_document:` / `search_query:` prefixes shift cosine values, so vectors of different schemes are not comparable.
- German retrieval is weak (2 or 3 of 7 German questions placed first), so full-text search stays primary.
- An unknown model id is answered by the loaded embedding model; only the response's `model` tells.
- With JIT loading and Auto-Evict, a chat model and an embedding model unload each other.

## The endpoint

Each provider may name an embeddings endpoint (migration 0021): a model, the dimension its vectors must have (1 to 8,192), a prefix scheme (`none`, or `nomic`: `search_document: ` before a memory, `search_query: ` before a query), and a base URL of its own (empty: the provider's), as llama.cpp needs a second instance for embeddings. Without a model, retrieval is full-text only.

**The API key.** The endpoint has a key of its own, encrypted with Data Protection like the chat key (its own purpose string). Without one, the provider's chat key is sent only when the endpoint is on the provider's own origin (scheme, host and port): an empty URL or one on the same server. A separate server never receives the chat key. So OpenAI for both works without typing the key twice, and a local chat server with a hosted embeddings service does not leak the chat key. Nor the reverse: the endpoint's own key goes only to the server it was entered for. A save that moves the endpoint to another server (its own URL, or the provider's base URL it falls back to) without a new key forgets the stored one. The save's answer says so (`embeddingKeyForgotten`), and the form tells the admin to enter the new server's key if it needs one. The provider's chat key follows the same rule since #90, by the provider's own base URL (`apiKeyForgotten`).

The providers page has an embeddings test: it embeds a short text as a memory is embedded, and reports the vector's dimension, the model that answered, and the latency. A wrong dimension or another model is reported by its code (`embedding_dimension_mismatch`, `embedding_model_substituted`). The form warns of LM Studio's Auto-Evict and of the German weakness.

## Calls

Every embeddings call goes through the gateway (`LlmGateway.EmbedAsync`) as an LLM job. It is logged in the call log with purpose `embedding`, the inputs as its messages (role `input`), no reply text, and the usage the server reports (0 on LM Studio), or an estimate when it reports none.

**A lane of its own.** The calls wait in the provider's embeddings lane (`LlmJob.Embeddings`), not its chat lane: it is often a server of its own, and a DM turn's query must not wait behind an Archivist call of minutes. The provider's max parallel calls apply to each lane, and saving the provider sets both.
- On one server for both (an empty embeddings URL), this can double the calls it gets at once.
- The backfill does not give way to a DM turn as the Archivist does. A batch is a few tens of milliseconds, the turn's own query goes ahead of it (interactive), and pausing would need the Archivist's turn bookkeeping for little gain.
- The one real cost, LM Studio's Auto-Evict swapping a JIT-loaded chat model and a JIT-loaded embedding model, is warned of in the form: load one of them by hand.

**Checks.** The gateway normalises each vector (a vector not finite or all zeros is `malformed_stream`). It then checks every vector against the configured dimension, and the response's `model` against the configured one by `LlmModels.Same`. A failed check ends the call with its code in the call log, and the caller uses none of the vectors. Nothing crashes, and no vector of the wrong shape or model is ever stored or compared.

**Text.** What is embedded is normalised as story names are (composed, no format characters). It is cut at a code point to 1,500 tokens by the calibrated characters per token of the provider's utility model in the adventure language. The embedding model's own usage cannot calibrate (0), and facts (400 code points) and summaries (1,500) never reach that cut. The cut keeps the server from cutting silently, and keeps one text making one vector.

## Vectors

`memory_vectors` holds one vector per memory: float32 little-endian BLOBs, with the provider, model, dimension and prefix scheme that made them (`VectorKey`), and the adventure.
- Retrieval compares only the vectors of the adventure's current provider's current key, so vectors of different models or schemes are never mixed in one comparison.
- Saving a provider deletes its vectors of any other key in the same transaction, and the memories are embedded again.
- A vector is stored only while its key is still the provider's. A batch whose call was out while the provider was saved with another model, dimension or scheme (or turned off, or deleted) stores nothing, so no vector of an old key outlives the save that deleted them.
- A vector goes with its memory (a rebuild's dropped rounds), its adventure and its provider (foreign key cascades). A memory dropped while its batch was out gets none.
- The base URL is not part of the key. The model id names the model, and moving the same model to another server keeps the vectors. An admin who moves to another build of a model under the same id changes the model name, or the scheme, to start afresh.

**Embedding in the background.** `MemoryEmbedder`, a hosted service, embeds memories as background LLM jobs:
- It is told when the Archivist stores a round and when a provider is saved, and looks every `GhostQuill:EmbeddingSweepInterval` (one minute) besides.
- It embeds the memories that lack a vector of their adventure's current key, newest first, 16 to a call, of one adventure at a time, and skips finished adventures.
- Providers are worked on side by side, one batch of each at a time. An endpoint that hangs for its whole call cap (`GhostQuill:EmbeddingCallTimeout`, two minutes) holds up no other provider.
- After each batch a provider rests `GhostQuill:EmbeddingBatchInterval` (one second). A round's new memories (at most 13) go at once; a backfill (memories from before the endpoint, or after a model or scheme change) goes at most 16 a second: 5,000 memories in about five minutes.
- **Failures about the whole endpoint** (`EmbeddingErrors.IsProviderWide`) store nothing and leave the provider alone for `GhostQuill:EmbeddingRetryDelay` (five minutes), or until it is saved. These are: unreachable, past its cap, the key or the model refused (HTTP 401, 403, 404), busy or down behind a proxy (408, 429, 502, 503, 504), a vector of the wrong dimension or from another model, an unreadable key, or the provider deleted while the call waited (`no_provider`, #90: nothing is left to back off, and the memories go to the adventure's next provider).
- **Any other failure may be one input's**, as llama.cpp's HTTP 500 "input is too large to process" is for a text over its physical batch size, or a vector of zeros. The batch is split in halves, down to single memories:
  - The others get their vectors.
  - The memories that failed alone are recorded only once the batch is done, and only if another memory of the batch got its vector, or the batch held that one memory alone. Each goes into `memory_vector_failures`, with its key and the provider's embeddings version, and is skipped until it is due again. It waits the retry delay, twice as long after each failure in a row, at most 2^10 times as long.
  - A batch of several inputs none of which worked is about the server: an outage answering 500, a dropped connection, or an error page sent with status 200. Nothing is recorded, and the provider is backed off. So after an outage no memory waits on its own, and every memory is embedded once the back-off has passed. The first version recorded each memory and kept the newest ones waiting for hours after a long outage.
  - Before this, one such input stalled the provider's backfill for good, as the same batch came back after every back-off, and biased retrieval towards the newest memories for good.
- **A save resets this.** Every save bumps the provider's `embedding_version`. A call made before a save backs nothing off, as its failure is about the old settings, and it marks no memory as failing. A save makes every recorded failure moot, as the admin may have fixed its cause.
- Only codes and memory ids are logged. The providers page shows a provider's newest failure about its whole endpoint since its last success or save, as a badge next to its models. It carries the embeddings version of the call that failed, so a failure of the settings before a save never shows under the new ones. It is kept in memory, so a restart clears it.
- A stop of the server waits, within the host's shutdown timeout, for the batches under way. They see the same stopping token, so their calls are cancelled and no store starts.

Finished adventures keep their vectors (rows, not schema, unlike ADR-0028's tables) until they are deleted.

## Retrieval

`EmbeddingRelevance` is always registered. It answers nothing, and makes no call, while the adventure's provider has no endpoint or none of the adventure's memories has a vector of the current key. Otherwise:
1. It embeds the query (the turn's sources joined, with the query prefix) as an interactive job. The API key is decrypted only now, once there are vectors to compare.
2. The call is capped at `GhostQuill:EmbeddingQueryTimeout` (one second) from the moment it is queued, so a late query is logged as `timeout`, also after a wait behind a batch. `LlmGateway` keeps the cap in both places and logs which one ran out (#65): `QueueWait` for a query that never left the queue, `CallCap` for one the server had.
3. It compares the query by brute force with the adventure's vectors of that key: one read of the BLOBs and a SIMD dot product, which is the cosine of normalised vectors.

`FtsMemoryRetrieval` runs this on the thread pool while the full-text search runs, so its time hides behind the search's.

If the call fails, times out, or fails a check, or the database fails, it answers nothing: its code is logged, and the retrieval goes on. Whatever else it throws, the retrieval catches. It never fails a turn.

**The score.** ADR-0026's seam took `max(full-text relevance, cosine)`. #24 adds the cosine with its own weight instead:

`score = … + 1.5 · relevance + 1.0 · shares + 1.0 · similarity`

`similarity = clamp((cosine − mean) / max(best − mean, 0.1), 0, 1)` over the candidates (the memories the prompt may show) that have a vector.

- **Relative, like BM25.** Embedding models give unrelated texts a cosine of about 0.4–0.5 and related ones 0.6–0.7, so the raw cosine would add a near-constant. Relative to the mean, the memory most like the turn scores 1 and the average 0. The spread floor of 0.1 keeps memories all much alike from being told apart by noise.
- **Weighed below a full match of words.** `SimilarityWeight` is 1.0: as much as sharing an entity, two thirds of a full match of words (1.5). Embedding models are weak in German, so they add to the full-text search rather than replace it. A max would let a weak model's cosine stand in for a missing word match at full weight.
- **Only with a vector.** A candidate without a vector adds nothing. Without any vector, every score is the full-text one bit for bit, so the prompt is byte for byte the FTS-only one. Tests pin this without an endpoint, without vectors, with a failing query, and with a late one.

## Speed

Measured by `MemoryRetrievalSpeedTests` on a desktop (debug build; release in brackets):
- 5,000 vectors of 768 dimensions: about 3.5 ms in memory (1 ms), and 18–20 ms read from the BLOBs (14.5 ms), median. SQLite's default page cache does not hold 15 MB, so the read costs the most. A larger page cache took it to 11 ms (debug) but grows each pooled connection; mmap did the same with its own risks. Neither is worth it at this scale (ADR-0011: revisit if measurements say so).
- The whole retrieval: 13 ms without the cosine and 24–25 ms with it (11 and 16.5 ms), the cosine overlapping the search. Since #69 searches for each action by itself, about 24–28 ms and 27–32 ms (debug) with two actions.
- The query's call: about 6 ms warm on LM Studio (research §3). A query past its timeout costs the turn the timeout: 1,011 ms measured at the default 1 s cap (315 ms at a 300 ms cap).

Like ADR-0026's test, it runs everywhere, CI included. It fails when the cosine over the BLOBs takes over 150 ms (headroom for slow shared runners), or the retrieval with it takes more than three times as long as without it, plus 10 ms, comparing the fastest of each side's runs.

## Considered options

- **The max of full-text relevance and cosine (ADR-0026's seam).** Rejected above.
- **The raw cosine as the similarity.** A near-constant offset; it barely orders anything.
- **Storing vectors under every key a memory was ever embedded with.** A model change back and forth would keep both, but there is no use for vectors of a model no longer configured.
- **Embedding in the Archivist's transaction or the turn-final hook.** It would make the Archivist's result wait for a second server, and a failing embeddings server retry the Archivist. A separate background pass, keyed by what is missing, also covers backfill, model changes and rebuilds the same way.
- **The chat lane.** A DM turn's query would wait behind background chat calls; on a separate server there is no reason to.
- **An in-memory cache of the vectors per adventure.** It would save the BLOB read (about 15 ms at 5,000), but cost 15 MB per adventure in play and an invalidation the triggers cannot see. Not needed at this scale.
- **Reusing the provider's chat key for any embeddings URL.** It would send the chat key to whatever server the embeddings field names.
