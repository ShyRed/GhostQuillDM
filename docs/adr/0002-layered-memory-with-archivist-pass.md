# Layered memory written by a separate Archivist pass; the DM never calls tools

The DM's prompt is assembled from a core block (always present), entity cards triggered by name or alias, retrieved memories ranked by recency + importance + relevance + entity overlap, and the most recent rounds verbatim. A separate post-round **Archivist** LLM call produces round summaries, facts, entity card and thread changes as schema-constrained JSON, which the server validates before applying. The narration call is plain streamed text with no tool calling.

We rejected in-loop self-editing memory via tool calls (MemGPT/Letta) because tool selection is unreliable on the 7–8B local models we promise to support, and it would add latency to the turn players wait for. Structured output (JSON schema) is far better supported across OpenAI-compatible servers than tool calling, and the Archivist can run while players write.

## Consequences

- Required model capability: JSON-schema structured output for the utility model, with a fallback chain (json_schema → json_object + schema in prompt → tolerant parse → one retry with the validation error). Measured against LM Studio, which refuses `json_object`, the chain steps down on a refused mode, carries the schema in the prompt in every mode and remembers the mode that works ([ADR-0020](0020-call-log-stores-full-prompts-and-json-chat-remembers-its-mode.md)).
- The Archivist is the slow-work turn-final hook `archivist`; its memory schema (rows with their round, thread history as one entry per change), its validation and the rebuild are [ADR-0021](0021-archivist-memory-rows-thread-history-and-rebuild.md). Entity cards (a history of values per field, pinned per value, whole-word alias triggers, facts linked when read) are [ADR-0023](0023-entity-cards-as-value-history-with-alias-triggers.md).
- Tool use by the DM (e.g. memory search) may be added later behind a per-provider capability flag, never as a requirement.
- The prompt's sections, their caps, compaction into round summaries, the stale-memory fallback and token calibration are [ADR-0025](0025-dm-prompt-sections-with-caps-a-persisted-verbatim-window-and-calibrated-tokens.md) (#19).
