# The edit window adds attempts, finality is a mark on the round, and a "turn final" hook runs once per round

The host may regenerate or edit the latest DM turn until the first action of the next round arrives; then the turn is **final**: mechanics apply (#13) and the Archivist runs (#17) (ADR-0003). #10 decides how that fits the event log (ADR-0001, ADR-0014) and gives later tickets one place to hook in.

**Regenerating and editing add attempts; nothing settled changes.** Every DM turn is already a list of attempts in `dm_turns`, and a round's DM turn is its newest attempt with status `done` (ADR-0014). #10 keeps that rule and adds a `kind` to each attempt, set when it is added:
- `generated`: the first generation, or the host starting a failed turn again;
- `regenerated`: the host asked for a new version during the edit window. It is a pending attempt like any other: an interactive LLM job, a fresh live key, streamed to everyone, stored with a `dm_turn` feed event by a new command, cancelled by finish and delete, not by pause;
- `edited`: the host's own text, inserted as `done` at once and verbatim, with no LLM call. Its `dm_turn` event shows it to everyone, and later prompts read it as the DM's assistant message.

An older `done` attempt of the round is **superseded**: it stays in the log as it was. Because `kind` is set on insert and nothing about a settled attempt changes, the `dm_turns_verbatim` trigger of migration 0005 needs no widening. A failed regeneration fails like any attempt, its `dm_turn_failed` event marked `regeneration`; the version before it is still the newest `done` attempt, so it stays the round's DM turn, and the window stays open.

We chose "newest done attempt" over a stored pointer to the current attempt: it needs no update of a settled row and no second source of truth, and every reader (the history in later prompts, the story's replay) already follows it.

**A regeneration uses the same inputs.** The round's actions are final once its DM turn has started (ADR-0015), and so are their condensed versions (ADR-0016), so the new attempt reads the same actions, chosen by the same reading rule, after the same past rounds. Only what the host may change meanwhile can differ: the campaign bible as it is now, and the characters with a player now. The opening (round 0) is regenerated from the opening's prompt; a failed regeneration of it never returns the adventure to Setup.

While a regeneration is written, the next round takes no action and no forced DM turn (`dm_turn_regenerating`; the round's phase reads `regenerating`), and the turn cannot be regenerated or edited again. Otherwise the first action could make the old version final while the new one is still streaming. Pausing lets a running regeneration finish, as for any DM turn; regenerating needs an Active adventure (`not_active`), editing does not, since it starts no DM call.

**What the DM read is recorded per attempt.** Each stored attempt records, per action of its round, whether its prompt showed the full text or the condensed version, whole or cut (`dm_turn_reads`, written in the transaction that stores the attempt). The story then says what the DM actually read instead of describing the rule. An edited attempt reads nothing; the story shows what the newest generated attempt read.

**Finality is a mark on the round, set once.** `rounds.final_dm_turn_id` and `final_at` are set in the transaction that closes the window, and triggers keep them honest: set once, only to the round's newest `done` attempt while none is pending; a final round gets no new attempt; an action of round *n* + 1 needs round *n* to be final first. The window closes:
- with the first action of the next round, inside that submit command;
- when the next round's DM turn starts with no action at all (the host forces it while everyone holds back), so a turn is never regenerated while the next one is written;
- when the adventure finishes. The story is over and its last round should be remembered, so its latest turn becomes final; a regeneration running then is dropped first (`adventure_finished`), so the previous good attempt becomes final.

A `dm_turn_final` feed event announces it. Regenerating or editing a final turn is refused with `dm_turn_final`.

**The "turn final" hook.** Later tickets register an `ITurnFinalHook` (#13 applies mechanical tags, #17 starts the Archivist). `TurnFinality` runs every hook:
- on the adventure's queue, as part of the command that made the turn final, after its commit and before that command hands the next round's DM turn to its runner, so a turn written next sees the effects;
- once per round: the window closes inside a command, so concurrent first submits serialize and only the first finds it open; never for a failed or superseded attempt, since only the newest `done` attempt can be marked final;
- recorded in `rounds.final_handled_at` after the hooks ran. At startup, before requests are served, a final round without it gets its hooks then, each as a command. So a server stop between the commit and the hooks loses nothing.

A hook is part of a command: it must not run another command, and slow work goes to `StartBackground`. It should not throw. One that throws fails the command after the turn is final, so the round's hooks stay unrecorded and all of them run again at the next start; a hook whose effect must not repeat keys it by round. We chose this over at-most-once delivery because a lost Archivist pass would leave a hole in memory for good, while a repeat can be made harmless. We chose an in-process interface over feed events or a table of jobs because every consumer lives in this process (ADR-0010).

**Across a restart** the window is derived from the database, so one that was open at a stop is still open after it. A regeneration cut short by the stop is recorded as failed (`interrupted`, marked as a regeneration), and its round keeps the version before it, still in its window.

## Consequences

- Migration 0008 adds `dm_turns.kind`, `rounds.final_dm_turn_id`, `final_at`, `final_handled_at` and `dm_turn_reads`. Rounds already played are made final up to the one whose next round has an action or a DM turn, and a finished adventure's last written round too; their hooks are recorded as run, since nothing was attached to them before #10. The latest turn of an adventure under way stays in its window.
- Only final turns may change game state or memory. #13 and #17 hook in here rather than at the DM turn being stored.
- A regeneration's cost is an interactive LLM job like any DM turn; the host's regenerate and edit share the action rate limit.
- Automatic retries are #11's; a failed regeneration is not retried by itself.
