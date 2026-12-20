# A transient DM failure is retried once, by itself, as a new attempt

Local LLM servers fail in passing: a model still loading answers 503, a busy one 429, a crashed one drops the stream halfway, llama.cpp puts an error inside an HTTP 200 stream. Before #11 every such hiccup failed the turn and waited for the host (ADR-0015), and a hiccup at the start sent the adventure back to Setup (ADR-0014). #11 decides how the DM retries and how that fits the event log.

**What is retried.** A DM call (a round's DM turn, a regeneration, the opening, the campaign bible) that fails with a transient error is tried once more, at once, with the same prompt:
- transient: `timeout`, `connection_failed`, `connection_lost`, `malformed_stream`, `empty_reply`, `provider_error`, and `http_error` with HTTP 5xx or 429 (`DmWork.IsTransient`);
- not retried: `context_too_small` (it fails before any call), other HTTP 4xx (a wrong key or model fails the same way again), our own codes (`no_provider`, `api_key_unreadable`, `server_error`), and work that finishing or deleting the adventure cancelled.

Once, not more: a provider that fails twice in a row is usually down or misconfigured, and the players are waiting. There is no delay before the retry either; a provider that needs longer fails the retry, and the host's Retry comes when they choose.

**A retry is a new attempt.** A command records the failed attempt with its error code and, in the same transaction, adds the next attempt at the round, of the same kind (`generated` or `regenerated`), with `dm_turns.auto_retry` set (migration 0009). The new attempt is pending at once, so the round never reads as failed in between, and a regeneration still blocks the next round's actions. A trigger keeps the promise: an automatic retry follows a failed attempt of the same round and kind that was not itself one. A persisted `dm_turn_retrying` event names the failed attempt's live key, which ends its live text everywhere (ADR-0013); the retry streams under its own key. Browsers drop the partial text and show the retry in its place: the stream restarts cleanly, and a replay shows the same.

We chose a new attempt over retrying inside the same attempt because the event log promises that settled attempts never change and every attempt has its own live key (ADR-0014). Retrying inside one attempt would have mixed two streams under one key, or needed a way to reset a live text, and would have lost the first error.

**The campaign bible** has no attempts and is DM-only (never streamed), so its retry is just a second call; the first error is only logged.

**After the retry.** If the retry fails too, the turn fails as before: its attempt is recorded with its own error code and a `dm_turn_failed` event. Players see "the DM is lost in thought", the host sees the reason and gets a Retry: the same `POST …/turn` that starts a DM turn (ADR-0015), so the same rules apply (host only, refused while Paused). The host's Retry is an ordinary attempt (`auto_retry` = 0) and gets its own automatic retry. A failed regeneration keeps the version before it (ADR-0017); the host retries by regenerating again. A failed opening or bible still returns the adventure to Setup (ADR-0014).

**Cancellation and pausing.** The retry runs in the same background work as the first call, so finishing or deleting the adventure cancels it like any DM call: if the finish comes first, the retry command finds the attempt settled and stops; if the retry was added first, the finish drops it. Pausing does not stop it.

## Consequences

- A round can hold several failed attempts; the history (each error code, which attempt was the automatic retry) is in `dm_turns` and in the feed, and the story marks a turn written on the automatic retry.
- Only a turn's newest finished attempt can become final (ADR-0017), so a failed attempt never applies mechanics or Archivist work, however many there were.
- A transient failure costs one more LLM call before anyone is told. A provider that is down makes every DM call take twice its failure time (twice the idle timeout for a stalled one).
- Condensing actions keeps its own one retry (ADR-0016), with its own list of transient errors.
