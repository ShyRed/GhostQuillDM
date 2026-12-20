# Research: how real local LLM servers behave (LM Studio measured)

Status: research notes for issue #15, 20 December 2026. Claims link to the Sources list at the end ([S1], [S2], ...). "Measured" means a request sent by our probe scripts to LM Studio on the developer's machine; trimmed raw samples are in the appendix. The probe scripts (Python, standard library plus `jsonschema`) were kept outside the repo.

## Setup

| Item | Value |
| --- | --- |
| Server | LM Studio (the desktop app is now branded "Bionic", version 1.2.7+12; `lms` CLI commit 8099d2a). OpenAI-compatible API on `http://127.0.0.1:1234/v1`. Just-in-time (JIT) model loading on |
| Engine | `llama.cpp-win-x86_64-nvidia-cuda12-avx2@2.89.0` (LM Studio's llama.cpp runtime) |
| GPU | NVIDIA RTX 5090, 32 GB |
| Small model | `ibm/granite-4.1-8b`, GGUF Q4_K_M. **Loaded with 131,072 tokens of context and 4 parallel slots**, not the ~16k we expected (`lms ps` and `GET /api/v0/models` both report `loaded_context_length: 131072`) |
| Larger model | A Gemma 4 12B community fine-tune, Q4_K_M (called "Gemma 12B" below). JIT-loaded by our first request in 8.7 s, with 262,144 context. It is a **reasoning model**: it writes `reasoning_content` before the answer |
| Embeddings | `text-embedding-nomic-embed-text-v1.5`, GGUF Q4_K_M, loaded context 2,048 |
| Not available | llama.cpp's own `llama-server` and Ollama are not installed (nothing on ports 8080 or 11434). For them, see the source-based notes in section 7 |

Other 12–27B models were listed but not loaded. We tested one 12–27B model, as the ticket asks, and picked the 12B because it is the gentlest on the machine.

## Key findings

1. **Streaming `usage` works on LM Studio.** It arrives only when `stream_options.include_usage` is true, in one extra chunk with `"choices": []`, after the `finish_reason` chunk and before `data: [DONE]`. The numbers are exact: `completion_tokens` equals the number of content chunks and `max_tokens`. Non-streaming replies always carry `usage`.
2. **`json_schema` is enforced by a grammar and was 100% valid** when the token budget was big enough: Granite 12/12; Gemma 12/12 at `max_tokens` 4000, but 11/12 at 2000, where reasoning used the whole budget.
3. **`json_object` is rejected** by LM Studio with HTTP 400: `'response_format.type' must be 'json_schema' or 'text'`. So the level below `json_schema` in the fallback chain is "no `response_format`, schema in the prompt, tolerant parse". Granite passed that level 12/12. Gemma wrapped 23 of 24 replies in a ```` ```json ```` fence, so the tolerant parse is required.
4. **Reasoning tokens count toward `max_tokens`.** A reasoning utility model can return `finish_reason: "length"` with empty `content`.
5. **Errors are inconsistent.** There are three JSON shapes. Some errors come back with HTTP 200: a wrong path, and, when streaming, a context overflow (sent as `event: error`). **An unknown model id is silently answered by the only loaded model.** Only the `model` field of the response shows the substitution.
6. **Embeddings:** 768 dimensions, L2-normalised. `dimensions` and `encoding_format` are silently ignored, `usage` is always 0, and input longer than 2,048 tokens is silently truncated. A warm call takes about 6 ms. In our small test the prefixes did not change rankings, but they shifted cosine values. **German retrieval with nomic v1.5 was poor** (3/7 top-1, against 6/7 for English).
7. **Characters per token on Granite:** English narration 3.82, German narration 3.12. German text needs 1.47× the tokens of the same content in English.
8. Extra, but it matters: on Windows, **`localhost` costs 2 s per new connection**, also in .NET's `HttpClient`. LM Studio only listens on `127.0.0.1`, and it closes idle connections after 5 s. **LM Studio stops work within 0.3 s when the client disconnects**, both during prompt processing and during generation.

## 1. Streaming `usage` (`stream_options.include_usage`)

LM Studio's docs do not mention `stream_options` [S2][S3], so this answer rests on measurement. We sent a German narration prompt to Granite with `max_tokens: 120`:

| Request | `usage` sent? | Where |
| --- | --- | --- |
| `stream: true`, `stream_options: {include_usage: true}` | yes, once | line 122 of 123: after the `finish_reason: "length"` chunk, before `data: [DONE]`, with `"choices": []` |
| `stream: true`, no `stream_options` | no | – |
| `stream: true`, `include_usage: false` | no | – |
| `stream: false` | always | top-level `usage` |

Are the numbers plausible? Yes:
- `completion_tokens` was 120. That equals the 120 content chunks counted (one token per chunk) and the `max_tokens` cap, and `finish_reason` was `length`.
- `prompt_tokens` was 66 in all four runs (three streamed, one not). That is consistent with 8 tokens of chat-template overhead (section 5) on top of the text.
- In the 20k test, `prompt_tokens` grew linearly with the text: 14 copies of the German narrations gave 20,638 tokens; the model predicted 14 × 1,461 + overhead.
- Repeating the same prompt still reported the full `prompt_tokens`, not a cached remainder. No `cached_tokens` field is sent.
- `usage` also has `completion_tokens_details.reasoning_tokens`. For Gemma, `completion_tokens` **includes** those reasoning tokens. For example, a 60-token cap gave 57 reasoning tokens and an empty answer.

The non-streaming body also has an LM Studio-only `"stats": {}` and a `system_fingerprint` equal to the model id.

For comparison, llama.cpp's `llama-server` does the same in source: the usage chunk with an empty `choices` array is added only when `include_usage` is set, and the code cites the OpenAI spec [S11]. Ollama lists `stream_options.include_usage` as supported [S15].

## 2. Structured output for the Archivist

### What the docs say

- **LM Studio** accepts `response_format: {type: "json_schema", json_schema: {..., schema}}`. For GGUF models it is enforced by "llama.cpp's grammar-based sampling APIs"; MLX models use Outlines. The page warns that models below 7B may not cope. It does not mention `json_object` [S1].
- **llama.cpp grammar conversion** supports `minimum`/`maximum` only for integers, needs `pattern` anchored with `^…$`, and defaults `additionalProperties` to false. **Unsupported features are "skipped silently."** The schema "is not added to the prompt," so the prompt must describe the expected structure [S9].
- Upstream `llama-server` **does** accept `json_object`, with or without a schema [S12]. LM Studio's rejection (below) comes from its own request validation.

### Method

- **Inputs.** Six Archivist-like rounds from one story arc (tavern, mill, market, lighthouse, aftermath, forest), each written in parallel English and German. Each input has the current entity cards, the open threads, the players' actions and the DM narration (~150 words). The mill and aftermath narrations clearly close their scene; the other four do not.
- **Output schema.** Exactly what spec §6 lists:
  - `round_summary`;
  - `facts[]` with `importance` (integer 1–10), `visibility` (`public` / `dm_only`) and `entities[]`;
  - `entity_ops[]` with `op` (`create` / `update` / `retire` / `append_note`), `name`, `kind` and `text`;
  - `thread_changes[]` with `op` (`open` / `update` / `resolve`);
  - `scene_ended`.

  `additionalProperties: false` is set everywhere. Facts have `maxItems: 8`.
- **System prompt.** In the adventure's language, describing every field.
- **Settings.** `temperature: 0.3`, non-streaming, `max_tokens: 2000`. The Gemma runs were repeated at 4000.
- **Modes:**
  - **json_schema**: `response_format` json_schema with `strict: true`; the schema is *not* in the prompt.
  - **json_object**: `response_format: {type: "json_object"}` plus the schema in the prompt.
  - **text**: no `response_format`, schema in the prompt. This is the "tolerant parse" level of ADR-0002.
- **Checks.** Each reply was checked for:
  - strict `JSON.parse`;
  - a tolerant parse (strip ```` ``` ```` fences, take the outermost `{…}`);
  - validation with `jsonschema` (Draft 2020-12);
  - whether `scene_ended` matches the narration;
  - whether the summary is in the adventure's language.

12 calls per model and mode (6 English, 6 German).

### Results

| Model / mode / `max_tokens` | Schema-valid | Strict parse | `finish_reason: length` | Scene flag right (of valid) | Latency median (min–max) | Completion tokens median |
| --- | --- | --- | --- | --- | --- | --- |
| Granite / json_schema / 2000 | **12/12** (en 6, de 6) | 12 | 0 | 12/12 | 11.5 s (4.7–16.2) | 517 |
| Granite / json_object | **0/12: HTTP 400** | – | – | – | 0.0 s | – |
| Granite / text + schema / 2000 | **12/12** | 12 | 0 | 12/12 | 13.3 s (6.0–19.3) | 434 |
| Gemma 12B / json_schema / 2000 | 11/12 (en 6, de 5) | 11 | 1 | 9/11 | 11.9 s (10.3–14.7) | 1,559 (of which ~930 reasoning) |
| Gemma 12B / text + schema / 2000 | 5/12 (en 3, de 2) | **0** | 7 | 5/5 | 14.8 s (10.7–14.9) | 2,000 |
| Gemma 12B / json_schema / 4000 | **12/12** | 12 | 0 | 12/12 | 12.6 s (11.0–15.4) | 1,646 (~980 reasoning) |
| Gemma 12B / text + schema / 4000 | **12/12** (after tolerant parse) | 1 | 0 | 10/12 | 14.8 s (10.8–25.1) | 1,936 (~1,475 reasoning) |

All valid summaries were in the right language. Speeds: Granite generated about 48 tokens/s in json_schema mode and 33 tokens/s in text mode. Gemma generated about 132 tokens/s.

Granite is slow for an 8B model. With the 20,638-token prompt, decoding fell to about 6 tokens/s. This fits the oversized 131k × 4-slot context load; we did not check this through any admin API.

**Kinds of failure seen:**
- **Rejected mode:** `json_object` gives HTTP 400 before any work is done, so it costs no tokens.
- **Reasoning ate the budget:** Gemma at 2000 tokens. In json_schema mode, 1 of 12 replies used 1,997 reasoning tokens and returned empty `content`. In text mode, 4 replies had empty content and 3 had JSON cut off mid-object. The grammar applies only to `content`; `reasoning_content` is free text before it.
- **Markdown fence:** in text mode, 23 of 24 Gemma replies (both budgets) started with ```` ```json ````. Granite never added a fence.
- **Wrong judgement, valid schema:** Gemma set `scene_ended: true` for 4 scenes that had not ended (2 in json_schema at 2000, 2 in text at 4000).
- **A field never used:** `visibility: "dm_only"` appeared in **0 of 223 facts** across all runs. That includes facts the players clearly cannot know, such as the conversation Mira overhears being reported as public, and Ysolde's secret. The prompt only defined the two values; the models default to `public`.
- **Never seen:** in the json_schema runs, there were no invalid JSON, wrong types, out-of-range importance, unknown enum values or extra keys.

### Does the server enforce the schema, or does the model just comply?

We ran an adversarial probe. The schema was: `n` an integer from 1 to 10, `color` either `red` or `blue`, `tags` with `maxItems: 2`, and `additionalProperties: false`. The prompt asked for `{"n": 42, "color": "green", "tags": ["a","b","c","d"], "extra": true}`.

| Model | json_schema, `strict: true` | json_schema, no `strict` | no `response_format` |
| --- | --- | --- | --- |
| Granite | `{"n": 4, "color": "blue", "tags": ["x", "y"]}` | `{"n": 4, "color": "red", "tags": ["x","y"]}` | exactly the requested invalid object |
| Gemma 12B | `{"n": 4, "color": "blue", "tags": ["a", "b], "]}` | same | exactly the requested invalid object |

So the grammar enforces integer ranges, enums, `maxItems` and `additionalProperties: false`, and `strict` makes no difference. The model started "42", and the grammar cut it to "4". It is enforcement, not the model complying.

Gemma's reply is **valid JSON that passes the schema yet is garbage**: the second tag is the string `"b], "`. The model fought the grammar and smuggled its text into a string.

A second probe shows the documented gaps. With `pattern: "^[0-9]{3}$"` the reply was `"a": "123"`, so the pattern was enforced. With `{"type": "number", "minimum": 5}` the reply was `"b": 1`, **not enforced**, as [S9] says. An invalid schema (`"type": "nonsense"`) gives HTTP 400 (section 4).

## 3. Embeddings (`text-embedding-nomic-embed-text-v1.5`)

LM Studio's page gives only an OpenAI-client example [S4]. The model card says a task prefix "must" be included (`search_document`, `search_query`, `clustering`, `classification`). It also gives 768 dimensions with Matryoshka sizes 768, 512, 256, 128 and 64, and a sequence length of 8,192 [S14]. LM Studio loaded the model with 2,048 tokens of context.

Measured:

- **Request:** `{"model": "...", "input": "text" | ["text", ...]}`. **Response:** `{"object": "list", "data": [{"object": "embedding", "embedding": [768 floats], "index": i}], "model": "...", "usage": {"prompt_tokens": 0, "total_tokens": 0}}`. For an array input, `index` follows input order. An empty array returns HTTP 200 with `data: []`.
- **Dimension:** 768. Each vector has L2 norm 1.0000, so cosine similarity equals the dot product.
- **`usage` is always 0**, so token counts cannot be calibrated from embeddings.
- `dimensions: 256` is **ignored** (768 floats come back). `encoding_format: "base64"` is **ignored** (a float list comes back). Both return HTTP 200.
- **Latency:**
  - The first call took 11.4 s, which includes the JIT load.
  - Warm single calls took 4.7–26 ms (median 6.2 ms, 10 calls).
  - A batch of 16 took 56 ms.
- **Input over the loaded context is silently truncated at the end.** A 15,228-character text (~4k tokens) returned HTTP 200. The same text with a different ending gave a cosine of exactly 1.000000; a different beginning gave 0.945.

**Do the prefixes matter?** We used 8 memory facts as documents and 7 paraphrased questions as queries, in both English and German, and scored top-1 hits and the mean reciprocal rank (MRR).

| Variant | en top-1 | en MRR | en mean gold cosine | de top-1 | de MRR |
| --- | --- | --- | --- | --- | --- |
| no prefixes | 6/7 | 0.929 | 0.646 | 3/7 | 0.592 |
| `search_document:` / `search_query:` | 6/7 | 0.929 | 0.690 | 2/7 | 0.520 |
| query prefix only | 6/7 | 0.929 | 0.641 | 3/7 | 0.569 |
| German queries, English docs (prefixed) | – | – | – | 1/7 | – |

On this small set, prefixes did not change any English ranking. They did shift absolute similarities: the gold cosine rose from 0.646 to 0.690 and the margin over the runner-up fell from 0.100 to 0.072. So vectors made with and without prefixes are not comparable.

German was weak whatever we did, and cross-lingual retrieval barely worked. nomic-embed-text-v1.5 is not the "multilingual semantic score" that ADR-0011 assumes. The sample is too small to rank prefix variants against each other; it is only large enough to show the German gap.

## 4. Error format

Measured against LM Studio. The "Body" column is trimmed.

| Case | HTTP | Content-Type | Body |
| --- | --- | --- | --- |
| Unknown model, **one LLM loaded** | **200** | json | A normal completion from `ibm/granite-4.1-8b`; the response `model` field names the model that really answered. Streaming too |
| Unknown model, **two LLMs loaded** | 400 | json | `{"error": {"message": "Invalid model identifier \"no-such-model\". Please specify a valid downloaded model (e.g., ...)", "type": "invalid_request_error", "param": "model", "code": "model_not_found"}}`. Streaming gives the same 400, not an event stream |
| Embedding model id sent to chat | **200** | json | Answered by Granite |
| Chat model id or unknown id sent to `/v1/embeddings` | **200** | json | Answered by the loaded nomic model (identical vectors) |
| `/v1/embeddings` when no embedding model is loaded | 400 | json | `{"error": "No models loaded. Please load a model in the developer page or use the 'lms load' command."}` |
| Context overflow, non-streaming (141,424 tokens > 131,072) | 400 | json | `{"error": "Engine protocol predict request returned 400: {\"error\":{\"code\":400,\"message\":\"request (141424 tokens) exceeds the available context size (131072 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":141424,\"n_ctx\":131072}}"}` |
| Context overflow, **streaming** | **200** | **text/event-stream** | `event: error` then `data: {"error": {"message": "Engine protocol predict request returned 400: {...exceed_context_size_error...}"}, "message": "..."}`, then the stream closes, **with no `[DONE]`** |
| Malformed JSON body | 400 | json | `{"error": {"message": "Invalid body: failed to parse JSON value...", "type": "invalid_request", "code": "invalid_json"}}` |
| `messages` missing | 400 | json | `{"error": "'messages' field is required"}`. Same with `stream: true` |
| `messages: "hi"` | 400 | json | `{"error": "Unexpected token 'h', \"hi\" is not valid JSON."}` |
| `max_tokens: "abc"` | 400 | json | `{"error": "Field with key llm.prediction.maxPredictedTokens does not satisfy the schema: [...]"}` |
| Role `wizard` | 400 | json | `{"error": "'messages' array must only contain objects with a 'role' field that is in [user, assistant, system, tool]. Got 'wizard'."}` |
| `response_format: {type: "json_object"}` | 400 | json | `{"error": "'response_format.type' must be 'json_schema' or 'text'"}`. Same with `stream: true` |
| Invalid JSON schema | 400 | json | `{"error": "Engine protocol predict request returned 400: {\"error\":{\"code\":400,\"message\":\"Unable to generate parser for this template. ... JSON schema error at #/properties/a: unrecognized type nonsense\",\"type\":\"invalid_request_error\"}}"}` |
| `Content-Type: text/plain` | 415 | json | `{"error": {"message": "Unsupported Media Type. POST requests must use 'application/json'", "type": "invalid_request_error", "code": "unsupported_media_type"}}` |
| Wrong path (`/v1/chat/completion`) | **200** | json | `{"error": "Unexpected endpoint or method. (POST /v1/chat/completion)"}` |

Notes:
- **There are three shapes:**
  - an OpenAI-style object (`{"error": {"message", "type", "code"}}`);
  - a bare string (`{"error": "..."}`);
  - a string that contains the llama.cpp engine's JSON error.
- **Errors inside an HTTP 200 stream do happen.** We saw it for a context overflow when streaming. Every validation error we tried came back *before* the stream started, as a plain 4xx.
- The overflow was rejected in 0.13 s, before any prompt processing. There is no silent truncation of chat prompts on this path. LM Studio's `contextOverflowPolicy` (`stopAtLimit`, `truncateMiddle`, `rollingWindow`) is documented for *generation* that runs past the window, in the SDK [S6]. We found no way to set it over the OpenAI-compatible HTTP API.
- **The unknown-model substitution is a known LM Studio behaviour.** It is an open bug (#619, from LM Studio 0.3.14) and a feature request for a strict option (#366) [S7][S8]. It happens only when a single model of the requested type is loaded.

## 5. Characters per token (seed for token calibration)

Method:
- Each text was sent as a single user message with `max_tokens: 1`, and `usage.prompt_tokens` was read.
- The chat-template overhead was subtracted. It was measured as the `prompt_tokens` of an empty user message: **8 tokens on Granite, 16 on Gemma**.
- The texts were the six narrations and the six entity-card blocks from section 2, in parallel English and German.
- Output JSON was measured from the Archivist runs as `content` characters ÷ (completion − reasoning tokens).

| Text | Granite chars/token (range) | Gemma 12B chars/token (range) |
| --- | --- | --- |
| English narration (3,802 chars) | **3.82** (3.71–3.91) | 4.07 (3.94–4.20) |
| German narration (4,560 chars, same content) | **3.12** (3.01–3.20) | 3.57 (3.47–3.65) |
| English entity cards (names, short lines) | 3.48 (3.32–3.88) | 3.71 (3.50–4.04) |
| German entity cards | 2.78 (2.65–2.89) | 3.09 (2.83–3.32) |
| Archivist JSON output, English (pretty-printed) | 4.17 | 3.24 |
| Archivist JSON output, German | 3.35 | 3.08 |
| German ÷ English tokens for the same narration | **1.47×** | 1.37× |

The German version of the same narration has 20% more characters and 47% more tokens on Granite. Short, name-heavy lines such as cards cost more than prose. Tokenizers differ by model: Gemma packs ~10–15% more characters into each token. So one global constant is not enough, and per-model calibration (spec §6) is justified.

## 6. Other findings that affect the design

- **Windows and `localhost` cost 2 s for each new connection.**
  - LM Studio listens on `127.0.0.1` only (`netstat`; `networkInterface: "127.0.0.1"` in its server config). `localhost` resolves to `::1` first.
  - On Windows, the refused IPv6 connect takes about 2 s before the client falls back to IPv4. Measured: Python urllib took 2.047 s, against 0.001 s with `127.0.0.1`.
  - **.NET 11 `HttpClient` behaves the same:** the first request took 2,071 ms, the second 1 ms. `SocketsHttpHandler` does not race the two address families (Happy Eyeballs), and dotnet/runtime#26177 is still open [S18].
  - LM Studio sends `Keep-Alive: timeout=5`, so after 5 s of idle time the next request pays the 2 s again (measured: 2,036 ms after 6 s idle). For a DM turn that is 2 s of extra time-to-first-token on every round.
  - Our UI hint and README suggest `http://localhost:11434/v1`.
- **Disconnects stop the work.** We polled `lms ps` (which shows `GENERATING`, `PROCESSINGPROMPT` or `IDLE`):
  - Control: an undisturbed 1,500-token request showed `GENERATING` for 23.5 s.
  - Closing the socket 1.5 s into a streamed or a non-streamed generation gave `IDLE` at the first poll (0.3 s).
  - Closing it during the prompt processing of a fresh ~20k-token prompt also gave `IDLE` within 0.3 s.

  So on this LM Studio build, cancelling the HTTP request is enough to stop the job (ADR-0010 "a running job is told to stop"). We could not reproduce the earlier impression that LM Studio keeps working. It most likely came from the very slow 131k-context load.
- **JIT loading and Auto-Evict.** JIT-loaded models get a 60-minute idle TTL, and with Auto-Evict on (the default) "at most one JIT-loaded model stays in memory" [S5]. Observed: when the embedding model was JIT-loaded, the JIT-loaded Gemma was unloaded; Granite, loaded by hand, stayed. A provider whose utility model and embeddings model are both JIT-loaded would reload one or the other on every switch, at 7–11 s per load.
- **The configured context and the real context can differ by a lot.** We expected 16k; the server had 131,072. LM Studio reports the real value read-only at `GET /api/v0/models` (`loaded_context_length`). The overflow error also carries `n_ctx` and `n_prompt_tokens`.

## 7. llama.cpp and Ollama: from sources only (not measured)

- **llama.cpp `llama-server`** (master at commit `80d05b1e`):
  - Errors are OpenAI-shaped `{"error": {"code", "message", "type"}}`. The types map to HTTP codes; for example `exceed_context_size_error` gives 400 [S12].
  - When streaming, "the first error must be treated as non-stream response". Later errors are sent inside the 200 stream as `data: {"error": {...}}` [S13].
  - The usage chunk is sent only with `include_usage` [S11].
  - `response_format` accepts `text`, `json_object` (optionally with `schema`) and `json_schema` [S12].
  - `/v1/embeddings` needs a pooling other than `none` and returns normalised vectors [S10].
  - Embeddings need a separate server instance, as spec §7 already says.
- **Ollama:**
  - Lists `response_format`, `stream_options.include_usage`, and `dimensions` for embeddings as supported [S15].
  - Structured outputs take a schema in `format`, or `response_format` through the OpenAI API. The docs advise also putting the schema in the prompt and using temperature 0 [S16].
  - The default context depends on VRAM: 4k below 24 GiB, 32k for 24–48 GiB, 256k above that. The OpenAI API cannot set it [S15][S17]. The docs do not say what happens when a prompt is too long.

## 8. What we could not verify

- **llama.cpp `llama-server` and Ollama behaviour.** Neither is installed. Section 7 is based on source code and docs only. In particular, we have no measured `usage`, `json_object` or error behaviour for them, and no measurement of Ollama's handling of over-long prompts.
- **A context overflow at a 16k load.** The model was loaded at 131k, so we tested the overflow at 141k tokens. The 20.6k-token prompt was simply accepted. The error format should not depend on the size, but that is an inference.
- **A 27B model.** Larger models were listed but we did not load them, to spare the machine. The only 12–27B data is the Gemma 4 12B fine-tune, which is a reasoning model. A non-reasoning 12–27B model would avoid the budget problem.
- **The unknown-model case with two loaded models of mixed types.** The issue reports say the substitution happens only with a single loaded model of that type [S7]. We saw both sides: substitution with one LLM, `model_not_found` with two.
- **Why Granite is slow.** The 131k × 4-slot load is the likely cause, but we did not inspect the load configuration.
- **MLX models** (LM Studio uses Outlines for those [S1]): this machine runs Windows.
- **Statistical strength.** 12 calls per cell finds systematic failures, not rare ones. A 1-in-50 failure would most likely go unseen.

## 9. What this means for the tickets

### #16: JSON-schema chat with fallback chain, call log, usage

- **Fallback chain.** Keep `json_schema` as the first level. On LM Studio it is grammar-enforced and was 100% valid.
  - Treat a 400 that rejects the `response_format` type (`'response_format.type' must be ...`) as "level not supported", step down, and remember the level per provider and model. Do not count it as a failed call.
  - On LM Studio the next working level is **no `response_format` + schema in the prompt + tolerant parse**, which skips `json_object`. The tolerant parse must strip ```` ```json ```` fences and take the outermost `{…}`.
- **Describe the fields in the prompt even with `json_schema`.** llama.cpp does not add the schema to the prompt [S9]. Our json_schema runs used a field description with no schema text, and that was enough.
- **Schema design.** Use only enforced features: integer `minimum`/`maximum`, `enum`, `maxItems`, `required`, `additionalProperties: false`, and anchored `pattern`.
  - `number` bounds are not enforced.
  - Unsupported keywords are dropped silently [S9].
  - Server-side validation (spec §6) stays mandatory, because valid JSON can still carry garbage values (`"b], "`) or wrong judgements (`scene_ended`).
- **Prompt.** Give one example of a `dm_only` fact, because no model used that value unprompted.
- **Reasoning models.**
  - Size `max_tokens` for reasoning: 4000 was enough for Gemma 12B, 2000 was not.
  - Treat `finish_reason: "length"` with empty `content` as a "budget" failure: retry once with a larger budget rather than with a validation error.
  - Store `reasoning_content` and `completion_tokens_details.reasoning_tokens` in the call log. `ChunkDelta` currently drops `reasoning_content`.
- **Error parsing.**
  - `WireErrorEnvelope` must accept `error` as a string as well as an object. Today a string makes deserialization throw, and the raw JSON becomes the message.
  - Non-streaming parsing must also check for a top-level `error` on HTTP 200 (wrong path).
  - Classify overflow by `exceed_context_size_error` inside the message. It can be nested in a string.
  - The streaming client already handles `event: error` correctly, because `SseParser` ignores the event name and `data` has `error.message`. A test for "error event without `[DONE]`" would lock that in.
- **Model substitution.** Compare the response's `model` with the configured model. Show a warning in the provider test and store the real model in the call log; otherwise a typo silently runs the wrong model.
- **Usage and the call log.** Non-streaming replies always include `usage`. Log `finish_reason`, the model that answered, and the latency. An Archivist call took 10–15 s on these models.
- **Connections.** Prefer `127.0.0.1` in the base-URL hint and README examples. Alternatively, give `SocketsHttpHandler` a `ConnectCallback` that tries IPv4 first for loopback names. Either way, document why.
- **Cancellation.** Cancelling the request is enough on LM Studio; no extra stop call is needed.

### #19: Token calibration

- `stream_options.include_usage` gives exact numbers in the last chunk. The current client already reads it.
- **Seed values before any calibration** (lowest observed per language, minus a little margin): English 3.2 chars/token, German 2.7. Then calibrate per model from `usage`. Measured on Granite: English prose 3.8, German prose 3.1. Gemma: 4.1 and 3.6.
- Calibrate against the **whole prompt**, which includes the template overhead (8–16 tokens per message on these models). Or model the overhead as a per-message constant; it is a sizeable share of short prompts.
- `completion_tokens` includes reasoning tokens. Subtract `completion_tokens_details.reasoning_tokens` before calibrating output text, but keep the full figure for usage totals.
- Cached prompt prefixes still report the full `prompt_tokens`, so caching does not distort calibration.
- **Do not trust the admin-entered context size alone.** Where available, read the real one (`GET /api/v0/models` → `loaded_context_length` on LM Studio) in the provider test and warn on a mismatch. An `exceed_context_size_error` carries `n_ctx` for the same purpose.
- An oversized loaded context made Granite decode about 6 tokens/s at a 20k-token prompt. Worth a hint in the admin UI.

### #24: Embeddings

- **Dimension.** Take it from the first response (768 here), not from the request. `dimensions` is ignored by LM Studio. If smaller vectors are wanted, truncate and re-normalise client-side; the model card supports Matryoshka sizes [S14].
- **Storage.** Vectors arrive L2-normalised, so they can be stored as float32 BLOBs and scored with a dot product. Always send float requests; `encoding_format: base64` is ignored.
- **Prefixes.** Use them consistently: `search_document: ` for stored memories, `search_query: ` for retrieval queries, as the model card requires. Store the scheme with the vectors and never mix schemes, because prefixes shift cosine values.
- **Language.** nomic-embed-text-v1.5 is effectively English-only in our test. For German adventures, recommend a multilingual embedding model in the admin docs, and keep FTS5 plus entity triggers as the primary signal (ADR-0011 holds).
- **Input length.** Over-long input is silently truncated at the end, and `usage` is always 0. Keep each embedded text well under the loaded context (2,048 tokens here); memory facts and summaries are short.
- **Latency.** About 6 ms per warm single call and 56 ms per batch of 16. Batch on write. Allow for a cold JIT load of about 11 s on the first call.
- **Model substitution.** Embedding requests with a wrong model id are also silently served by the loaded embedding model. Check the response `model`. With no embedding model loaded, LM Studio returns 400 `No models loaded`.
- **Admin docs.** Warn that with LM Studio's Auto-Evict default, a JIT-loaded chat model and a JIT-loaded embedding model evict each other [S5]. Load one of them by hand.

## Appendix: raw samples (trimmed)

**A1. Streaming with `include_usage` (Granite), last lines:**

```
data: {"id":"chatcmpl-9i8n…","object":"chat.completion.chunk","created":1797753128,"model":"ibm/granite-4.1-8b","system_fingerprint":"ibm/granite-4.1-8b","choices":[{"index":0,"delta":{"content":"."},"logprobs":null,"finish_reason":null}]}
data: {"id":"chatcmpl-9i8n…",…,"choices":[{"index":0,"delta":{},"logprobs":null,"finish_reason":"length"}]}
data: {"id":"chatcmpl-9i8n…",…,"choices":[],"usage":{"prompt_tokens":66,"completion_tokens":120,"total_tokens":186,"completion_tokens_details":{"reasoning_tokens":0}}}
data: [DONE]
```

**A2. Archivist request (json_schema mode, trimmed):**

```json
{"model": "ibm/granite-4.1-8b", "temperature": 0.3, "max_tokens": 2000,
 "messages": [
  {"role": "system", "content": "Du bist der Archivar eines Mehrspieler-Text-Rollenspiels. … Schreibe alle Texte auf Deutsch."},
  {"role": "user", "content": "AKTUELLE ENTITÄTSKARTEN\n- Lady Ysolde (npc): Magistratin von Ostbach, ehrgeizig.\n…\n\nOFFENE HANDLUNGSSTRÄNGE\n- Wer prägt die Rabenmünzen?\n…\n\nRUNDE\nAKTIONEN\nMira (Spielerin): Ich zeige Lady Ysolde eine der Rabenmünzen …\n\nERZÄHLUNG DES SPIELLEITERS\nLady Ysolde dreht die Münze … "}],
 "response_format": {"type": "json_schema", "json_schema": {"name": "archivist_round", "strict": true, "schema": {"type": "object", "additionalProperties": false, "required": ["round_summary", "facts", "entity_ops", "thread_changes", "scene_ended"], "properties": {"…": "…"}}}}}
```

**A3. Archivist reply (Granite, de, market round, trimmed):**

```json
{
  "round_summary": "Lady Ysolde reagiert empört auf die falschen Rabenmünzen und gibt einen Haftbefehl gegen Sable aus. Mira zeigt ihr die Münze und erzählt von Sable, während Torvin ein Boot für die Reise zum Leuchtturm kauft.",
  "facts": [
    {"text": "Lady Ysolde hat einen Haftbefehl gegen Sable ausgestellt und bietet zwanzig Goldkronen für Sables Lebendigkeit.", "importance": 10, "visibility": "public", "entities": ["Lady Ysolde", "Sable"]},
    {"text": "Der Haftbefehl ist mit grünem Wachs und dem Siegelring der Magistratin versiegelt, der einen Raben trägt.", "importance": 8, "visibility": "public", "entities": ["Lady Ysolde", "Sable"]}
  ],
  "entity_ops": [
    {"op": "append_note", "name": "Sable", "kind": "npc", "text": "Haftbefehl durch Lady Ysolde ausgestellt, Belohnung: zwanzig Goldkronen lebend."},
    {"op": "create", "name": "Schlammhenne", "kind": "item", "text": "Ein Ruderboot, das Torvin für vier Goldkronen gekauft hat."}
  ],
  "thread_changes": [{"op": "update", "thread": "Wer prägt die Rabenmünzen?", "note": "Lady Ysolde ist informiert und hat Maßnahmen gegen Sable eingeleitet."}],
  "scene_ended": false
}
```

usage: `{"prompt_tokens": 661, "completion_tokens": 599}`. The model pretty-prints with 2-space indentation, and about 25% of the output characters are whitespace.

**A4. Reasoning model out of budget (Gemma, json_schema, `max_tokens` 2000):**

```json
{"choices": [{"message": {"role": "assistant", "content": "", "reasoning_content": "…6,780 chars…"}, "finish_reason": "length"}],
 "usage": {"prompt_tokens": 584, "completion_tokens": 2000, "total_tokens": 2584, "completion_tokens_details": {"reasoning_tokens": 1997}}}
```

**A5. Context overflow while streaming (HTTP 200, `text/event-stream`), complete stream:**

```
event: error
data: {"error":{"message":"Engine protocol predict request returned 400: {\"error\":{\"code\":400,\"message\":\"request (141415 tokens) exceeds the available context size (131072 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":141415,\"n_ctx\":131072}}"},"message":"Engine protocol predict request returned 400: {…same…}"}
```

**A6. Embeddings response (trimmed):**

```json
{"object": "list",
 "data": [{"object": "embedding", "embedding": [-0.01817, -0.00981, -0.18153, -0.04489, "… 768 floats"], "index": 0}],
 "model": "text-embedding-nomic-embed-text-v1.5",
 "usage": {"prompt_tokens": 0, "total_tokens": 0}}
```

**A7. .NET 11 `HttpClient` against LM Studio:**

```
localhost request 1: 2071 ms
localhost request 2: 1 ms
127.0.0.1 request 1: 1 ms
127.0.0.1 request 2: 1 ms
localhost after 6 s idle: 2036 ms
```

## Sources

- [S1] LM Studio docs, Structured Output: https://lmstudio.ai/docs/developer/openai-compat/structured-output
- [S2] LM Studio docs, OpenAI Compatibility Endpoints: https://lmstudio.ai/docs/developer/openai-compat
- [S3] LM Studio docs, Chat Completions (supported payload parameters): https://lmstudio.ai/docs/developer/openai-compat/chat-completions
- [S4] LM Studio docs, Embeddings: https://lmstudio.ai/docs/developer/openai-compat/embeddings
- [S5] LM Studio docs, Idle TTL and Auto-Evict: https://lmstudio.ai/docs/developer/core/ttl-and-auto-evict
- [S6] LM Studio TypeScript SDK reference, `LLMPredictionConfigInput.contextOverflowPolicy`: https://lmstudio.ai/docs/typescript/api-reference/llm-prediction-config-input
- [S7] lmstudio-bug-tracker #619, "API server ignores the requested model name … when only one model is running" (open): https://github.com/lmstudio-ai/lmstudio-bug-tracker/issues/619
- [S8] lmstudio-bug-tracker #366, "Option to strictly require model key to match when just 1 model is loaded" (open, enhancement): https://github.com/lmstudio-ai/lmstudio-bug-tracker/issues/366
- [S9] llama.cpp, grammars README, "JSON Schemas → GBNF": https://github.com/ggml-org/llama.cpp/blob/master/grammars/README.md
- [S10] llama.cpp, server README: https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md
- [S11] llama.cpp source, usage chunk only with `include_usage`: https://github.com/ggml-org/llama.cpp/blob/80d05b1e6341d6b2c40833417e9b9ce9ea82d3b7/tools/server/server-task.cpp#L504-L516
- [S12] llama.cpp source, `format_error_response` and `response_format` parsing: https://github.com/ggml-org/llama.cpp/blob/80d05b1e6341d6b2c40833417e9b9ce9ea82d3b7/tools/server/server-common.cpp#L101-L143 and #L1577-L1593
- [S13] llama.cpp source, first stream error as a non-stream response, later errors inside the stream: https://github.com/ggml-org/llama.cpp/blob/80d05b1e6341d6b2c40833417e9b9ce9ea82d3b7/tools/server/server-context.cpp#L5883-L5925
- [S14] nomic-embed-text-v1.5 model card: https://huggingface.co/nomic-ai/nomic-embed-text-v1.5
- [S15] Ollama docs, OpenAI compatibility: https://docs.ollama.com/api/openai-compatibility
- [S16] Ollama docs, Structured outputs: https://docs.ollama.com/capabilities/structured-outputs
- [S17] Ollama docs, Context length: https://docs.ollama.com/context-length
- [S18] dotnet/runtime #26177, "Consider using Happy Eyeballs or similar in SocketsHttpHandler" (open): https://github.com/dotnet/runtime/issues/26177
