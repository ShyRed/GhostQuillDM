# The edit window adds attempts, finality is a mark on the round, and "turn final" hooks run from a durable outbox

The host may regenerate or edit the latest DM turn until the first action of the next round arrives; then the turn is **final**: mechanics apply (#13) and the Archivist runs (#17) (ADR-0003). #10 decides how that fits the event log (ADR-0001, ADR-0014) and gives later tickets one place to hook in.

**Regenerating and editing add attempts; nothing settled changes.** Every DM turn is already a list of attempts in `dm_turns`, and a round's DM turn is its newest attempt with status `done` (ADR-0014). #10 keeps that rule and adds a `kind` to each attempt, set when it is added:
- `generated`: the first generation, or the host starting a failed turn again;
- `regenerated`: the host asked for a new version during the edit window. It is a pending attempt like any other: an interactive LLM job, a fresh live key, streamed to everyone, stored with a `dm_turn` feed event by a new command, cancelled by finish and delete, not by pause;
- `edited`: the host's own text, inserted as `done` at once and verbatim, with no LLM call. Its `dm_turn` event shows it to everyone, and later prompts read it as the DM's assistant message.

An older `done` attempt of the round is **superseded**: it stays in the log as it was. Because `kind` is set on insert and nothing about a settled attempt changes, the `dm_turns_verbatim` trigger of migration 0005 needs no widening. A failed regeneration fails like any attempt, its `dm_turn_failed` event marked `regeneration`; the version before it is still the newest `done` attempt, so it stays the round's DM turn, and the window stays open.

We chose "newest done attempt" over a stored pointer to the current attempt: it needs no update of a settled row and no second source of truth, and every reader (the history in later prompts, the story's replay) already follows it.

**A regeneration uses the same inputs.** The round's actions are final once its DM turn has started (ADR-0015), and so are their condensed versions (ADR-0016), so the new attempt reads the same actions, chosen by the same reading rule, after the same past rounds. Everything else is read as for any DM turn starting now: the campaign bible, the characters with a player, the provider and its context size. If those changed, the prompt can differ, and so can what the reading rule picks (the attempt records what it read). The opening (round 0) is regenerated from the opening's prompt; a failed regeneration of it never returns the adventure to Setup.

While a regeneration is written, the next round takes no action and no forced DM turn (`dm_turn_regenerating`; the round's phase reads `regenerating`), and the turn cannot be regenerated or edited again. Otherwise the first action could make the old version final while the new one is still streaming. Pausing lets a running regeneration finish, as for any DM turn; regenerating needs an Active adventure (`not_active`), editing does not, since it starts no DM call.

**What the DM read is recorded per attempt.** Each stored attempt records, per action of its round, whether its prompt showed the full text or the condensed version, whole or cut (`dm_turn_reads`, written in the transaction that stores the attempt). The story then says what the DM actually read instead of describing the rule. An edited attempt reads nothing; the story shows what the newest generated attempt read.

**An edit names the version it was made from.** The edit request carries the attempt the host started from. If another version became the turn meanwhile (a regeneration, or an edit from another tab), it is refused (`dm_turn_changed`) instead of silently replacing the newer version. The open editor says so when the new version arrives and can load it. Bidirectional override characters are stripped from the text, as in OOC chat; nothing else is changed.

**Finality is a mark on the round, set once.** `rounds.final_dm_turn_id` and `final_at` are set in the transaction that closes the window, and triggers keep them honest: set once, only to the round's newest `done` attempt while none is pending; a final round gets no new attempt; an action of round *n* + 1 needs round *n* to be final first. The window closes:
- with the first action of the next round, inside that submit command;
- when the next round's DM turn starts with no action at all (the host forces it while everyone holds back), so a turn is never regenerated while the next one is written;
- when the adventure finishes. The story is over and its last round should be remembered, so its latest turn becomes final. A regeneration running then is dropped first, with a `dm_turn_failed` event (`regeneration`, `adventure_finished`) so every browser settles back on the good version, and that version becomes final. #13's mechanics therefore also apply to a finished adventure's last turn, which is accepted.

A `dm_turn_final` feed event announces it. Regenerating or editing a final turn is refused with `dm_turn_final`. A trigger also refuses a round's DM turn while the turn before it is open (the window closes before it starts) and `final_at` without `final_dm_turn_id`.

**The "turn final" hooks run from a durable outbox.** Later tickets register an `ITurnFinalHook` with a stable name (#13 applies mechanical tags, #17 runs the Archivist).
- The transaction that makes a turn final also inserts one row per registered hook into `turn_final_jobs`. The idempotency key is (round, hook): a round gets one job per hook, and never one for a failed or superseded attempt, because only the newest `done` attempt can be marked final. The window closes inside a command, so concurrent first submits serialize and only the first adds jobs.
- A dispatcher (`TurnFinality`) runs each adventure's jobs per hook strictly in round order: a hook's job for round *n* waits until its jobs for the earlier rounds are done. Each run is a command of the adventure. The first pass runs inside the command that made the turn final, after its commit and before that command hands the next round's DM turn over, so a turn written next normally sees the effects.
- **Database work** (#13): the hook gets the job's open transaction and does its writes there. They commit together with the job's `done` mark, so the effect happens exactly once, whatever fails or stops in between. A failure rolls both back.
- **Slow work** (#17): the hook starts background work and returns `Started`. The job stays `running` until that work calls `CompleteAsync`, whose database work commits with the `done` mark, or `FailAsync`. A server stop meanwhile leaves it `running`. At the next start it goes back to `pending` and runs again, so #17 has its durable record without a table of its own.
- **Failures**: a failed result or an exception is retried with backoff (`TurnFinalRetryDelay`, doubling each try). Only the error code and the exception's type are logged, never its message, which may quote player or provider text. After `TurnFinalMaxAttempts` tries the job is left `failed` in the database and logged as an error, for admins; an admin UI can come later. A failed job holds back that hook's later rounds, which keeps the order honest. A hook failure never fails the request that made the turn final (the action, forced turn or finish succeeds), never blocks the adventure's queue or its next turn, and never stops the server from starting.
- **Restart**: startup only resets `running` jobs and resumes the dispatcher in the background. No hook runs before the server is up.

A hook runs inside a command: it must not run another command, and it must be short. Slow work goes to `StartBackground`.

We chose an outbox over "run the hooks, then mark them handled" because that version re-ran every hook after a crash between the two, re-ran them out of order after a failure, crashed startup on a hook that kept throwing, and did not cover background work at all. We chose an in-process interface over feed events or an external queue because every consumer lives in this process (ADR-0010).

**Across a restart** the window is derived from the database, so one that was open at a stop is still open after it. A regeneration cut short by the stop is recorded as failed (`interrupted`, marked as a regeneration), and its round keeps the version before it, still in its window.

## Consequences

- Migration 0008 adds `dm_turns.kind`, `rounds.final_dm_turn_id`, `final_at`, `turn_final_jobs` and `dm_turn_reads`. Rounds already played are made final up to the one whose next round has an action or a DM turn, and a finished adventure's last written round too. They get no jobs, since nothing was attached to the hook before #10. The latest turn of an adventure under way (or paused) stays in its window.
- Every version of a turn stays in the feed, edits included, each with its full text, so a host who edits often makes every browser's full replay longer. That is accepted: edits are rate-limited, and the feed is the record of what everyone saw.
- A paused adventure's window can stay open indefinitely; the host may still edit then, not regenerate.
- Only final turns may change game state or memory. #13 and #17 hook in here rather than at the DM turn being stored.
- A regeneration's cost is an interactive LLM job like any DM turn; the host's regenerate and edit share the action rate limit.
- Automatic retries are #11's; a failed regeneration is not retried by itself.
