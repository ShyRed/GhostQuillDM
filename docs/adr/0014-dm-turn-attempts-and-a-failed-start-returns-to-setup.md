# DM turns are stored as attempts; a failed start returns the adventure to Setup

Starting an adventure (#8) is the first time the DM writes anything, so it fixes how the event log stores DM turns and what happens when an LLM call fails.

**Rounds and attempts.** The event log (ADR-0001) gets two tables:
- `rounds`: one row per round of an adventure, numbered from 0 (the opening narration, ADR-0003). Actions (#9) will reference it; finality and the edit window (#10) add columns to it.
- `dm_turns`: one row per **attempt** at a round's DM turn. The first generation is attempt 1. Later retries (#11) and regenerations or host edits (#10) each add a row; none changes an old one. The round's DM turn is its newest attempt with status `done`. A `failed` attempt keeps its error code but no text: spec §5 discards the partial text.

Triggers make the log hold its promise:
- rows cannot be deleted while their adventure exists, so only deleting the adventure removes them (SQLite deletes the parent row before it cascades);
- a finished attempt's text cannot change.

Every attempt streams under its own live key `turn:<roundId>:<attempt>` (ADR-0013). Its finished text arrives in a `dm_turn` feed event that names that key. The `adventure_state` event of a failed start, or of a finish, names it too, so the live text ends everywhere. No user ids are stored: the DM writes these rows, and they hold no prompts.

**The start runs as background work.** The start command does only two things in one transaction: it moves the adventure to Active and marks its campaign bible as pending. Then it starts background work with `AdventureCommandQueue.StartBackground` (ADR-0010):
1. Generate the bible. It is collected, never streamed, because it is DM-only.
2. In a new command, store the bible, open round 0 with a pending attempt, and start the next piece of background work.
3. Stream the opening.
4. In a new command, store the finished turn together with its feed event.

Both LLM calls are **interactive jobs** of the adventure's provider. The host and the players are waiting for the adventure to begin, and the bible is part of that wait.

**A failed start returns to Setup.** If the bible or the opening fails, a command does three things:
- records the error code: LlmClient's `provider_error`, `http_error`, `connection_failed`, `connection_lost`, `malformed_stream` or `timeout`, or our own `empty_reply`, `no_provider`, `api_key_unreadable` or `server_error`;
- moves the adventure back to Setup;
- appends an `adventure_state` event that carries the failure.

The host sees why and can change the settings (only Setup allows that), for example the provider or a premise the model chokes on. Then they press Start again. Starting again generates a fresh bible, because the settings may have changed, and a new attempt at round 0. The failed attempt stays in the log.

We chose this over keeping the adventure Active with a "retry" action:
- Nothing has been played before round 0 exists, so going back loses nothing.
- Setup is the only state in which the cause, usually the provider, can be fixed.
- It needs no extra button that #11 would replace.

#11 brings the automatic retry and the host's Retry button for failed turns. It may then retry a failed opening in place instead.

**Work cut short by a restart.** The queues keep nothing durable. At startup, before requests are served, every bible or attempt still marked pending is recorded as failed with `interrupted`. A start it belonged to returns to Setup. Nothing waits forever for work that died with the old process.

## Consequences

- #9–#11 extend `rounds` and `dm_turns` with columns; they never rewrite the rows.
- Finishing an adventure while its opening is still being written drops that turn: the attempt is recorded as failed (`adventure_finished`).
- Deleting an adventure while it starts makes the background work find nothing and stop.
- A host who changes the premise after a failed start gets a bible that fits the new premise. A host who edited the bible in between loses that edit.
