# DM turns are stored as attempts; a failed start returns the adventure to Setup

Starting an adventure (#8) is the first time the DM writes anything, so it fixes how the event log stores DM turns and what happens when an LLM call fails.

**Rounds and attempts.** The event log (ADR-0001) gets two tables:
- `rounds`: one row per round of an adventure, numbered from 0 (the opening narration, ADR-0003). Actions (#9) will reference it; finality and the edit window (#10) add columns to it.
- `dm_turns`: one row per **attempt** at a round's DM turn. The first generation is attempt 1. Later retries (#11) and regenerations or host edits (#10) each add a row; none changes an old one. The round's DM turn is its newest attempt with status `done`. A `failed` attempt keeps its error code but no text: spec §5 discards the partial text.

Triggers make the log hold its promise:
- rows cannot be deleted while their adventure exists, so only deleting the adventure removes them (SQLite deletes the parent row before it cascades);
- an attempt changes only while it is `pending`: it becomes `done` or `failed` once, and after that nothing about it changes;
- a round never moves to another adventure or number.

If a later ticket adds a column to `dm_turns` that is set after the attempt settled, it must widen that trigger on purpose.

Every attempt streams under its own live key `turn:<roundId>:<attempt>` (ADR-0013). Its finished text arrives in a `dm_turn` feed event that names that key. The `adventure_state` event of a failed start, or of a finish, names it too, so the live text ends everywhere. No user ids are stored: the DM writes these rows, and they hold no prompts.

**The start runs as background work.** The start command does three things in one transaction:
- moves the adventure to Active;
- marks a new generation of its campaign bible as pending, or, if a finished bible is kept from an earlier start, opens round 0 with a new attempt right away;
- appends an `adventure_state` feed event.

Then it starts background work with `AdventureCommandQueue.StartBackground` (ADR-0010):
1. Generate the bible. It is collected, never streamed, because it is DM-only.
2. In a new command, store the bible (only if its generation is still the pending one) and open round 0 with a pending attempt.
3. Stream the opening.
4. In a new command, store the finished turn together with its feed event.

Both LLM calls are **interactive jobs** of the adventure's provider. The host and the players are waiting for the adventure to begin, and the bible is part of that wait. Each call asks for at most `GhostQuill:DmMaxTokens` tokens (since #19 at most a quarter of the context, too, ADR-0025). It ends as `timeout` after `GhostQuill:LlmCallTimeout`, counted from when it leaves the provider's queue. The wait in the queue depends on other adventures, so it does not count; only finishing or deleting the adventure ends it. An opening cut off by `max_tokens` is kept, and its attempt records the finish reason `length`.

**A bible cut off by its token cap is written once more with a larger one** (#87). A model that thinks before it writes can spend most of the cap on that, and the bible then breaks off in mid-word. An opening or DM turn that breaks off is seen by everyone, and the host can have a turn written again; the bible is DM-only, so nobody would notice, and every later turn is written from it. So the bible alone gets a second call: the same prompt, four times the first cap, at most half of the context and at most what the context leaves beside the prompt by the calibrated estimate (ADR-0025). Without room for more than the first cap there is no second call, and it is not retried when it fails (ADR-0018), so a start makes at most three bible calls. If it does not finish the bible either, the start still goes on with the longer of the two texts, each ended at its last complete sentence or line: a shorter bible is worth more to the table than a start that would fail the same way again. What the second call wrote before it failed counts, because a slow model may reach `LlmCallTimeout` with most of a long reply written. The server log warns of a bible kept that way, without any of its text. Only when neither text has a complete sentence or line (headings alone do not count: nobody could play from them) does the start fail, with what happened last. We did not raise the first cap: a model that finishes within it would gain nothing, and one that never stops would run four times as long.

**A transient failure is retried once first** (#11, ADR-0018). A bible call that fails with a transient error is made once more; an opening that does is retried as a new attempt at round 0, under its own live key, after a `dm_turn_retrying` event that ends the failed attempt's live text. Only when the retry fails too, or the failure is not worth retrying, does the start fail.

**A failed start returns to Setup.** If the bible or the opening still fails, a command does three things:
- records the error code: LlmClient's `provider_error`, `http_error`, `connection_failed`, `connection_lost`, `malformed_stream` or `timeout`, or our own `empty_reply`, `empty_reply_cut_off` (since #11), `no_provider`, `api_key_unreadable` or `server_error`;
- moves the adventure back to Setup;
- appends an `adventure_state` event that carries the failure.

The host sees why and can change the settings (only Setup allows that), for example the provider or a premise the model chokes on. Then they press Start again:
- A bible that failed is generated anew.
- A finished bible is kept, with any edits the host made in the meantime. Only the opening is written again, as a new attempt at round 0. The failed attempt stays in the log.

We chose this over keeping the adventure Active with a "retry" action:
- Nothing has been played before round 0 exists, so going back loses nothing.
- Setup is the only state in which the cause, usually the provider, can be fixed.
- It needs no extra button that #11 would replace.

#11 brought the automatic retry and the host's Retry button for failed turns. It kept this rule for the opening: after the automatic retry also fails, the start returns to Setup, because the reasons above still hold and a failure that survives a retry usually needs a change only Setup allows.

**Finishing, deleting and pausing.** Finishing or deleting an adventure cancels the work of its start in progress: a queued call never runs, a running call stops, so the provider is free for other adventures at once. The cancelled work records nothing:
- finishing marks the pending bible or attempt as failed (`adventure_finished`) in its own transaction;
- deleting removes them with the adventure.

Pausing does not stop a call already under way: the turn finishes and is recorded while Paused. Later tickets stop new turns while paused.

**Work cut short by a restart.** The queues keep nothing durable. At startup, before requests are served, every bible or attempt still marked pending is recorded as failed with `interrupted`. A start it belonged to returns to Setup. Nothing waits forever for work that died with the old process.

## Consequences

- #9–#11 extend `rounds` and `dm_turns` with columns and new rows; they never rewrite settled rows.
- A late result can only settle its own bible generation or attempt. One that arrives after a finish, a delete, a restart or a newer start finds nothing to settle.
- A user deleted while they host an adventure alone takes the adventure with them outside its queue. That path does not cancel the adventure's work; the work then finds nothing to record.
- A host who changes the premise after a failed opening keeps the bible written for the old premise unless they edit it. A failed or missing bible is always written anew; there is no host action to regenerate a finished one yet.
- A turn is written from the bible as it was when the turn began. An edit made while the opening runs applies from the next turn.
