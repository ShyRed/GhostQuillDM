# Actions are one row per character and round, hidden until the DM turn starts; a failed turn waits for the host

The player phase (#9) adds actions to the event log (ADR-0001) and the loop from one round's DM turn to the next.

**One row per character and round.** `actions` references the round and the character (a real foreign key, `ON DELETE SET NULL`, plus the character's name as it was when the action was last written; no user id, because `users.id` is reused after a delete).
- The character's player submits the action and may replace it as often as they like until the round's DM turn starts. Earlier drafts are not kept: the DM never saw them, so they are not part of the story.
- When the DM turn starts, every character with a player that has no action gets a `holding_back` row. The event log then says what every character did in the round, and later rounds' prompts and the Archivist can tell holding back from "not in the story yet".
- The round's actions are final once its DM turn has an attempt. Triggers refuse new rows, changes to their text and deletes; only deleting the adventure removes them. Later columns (#23's condensed text, #13's roll) are set before the turn starts, or widen the trigger on purpose: #23 lets a condense job still running when the turn starts settle once (ADR-0016).

**A round opens when the DM turn before it is stored.** The command that stores a DM turn also inserts the next round's row, so `rounds.created_at` is when its player phase opened (turn deadlines, #12, count from it). The phase is derived, never stored: no attempt yet means the player phase, a pending attempt means the DM is writing, a failed newest attempt means the round failed.

**The text stays with its author until the DM turn starts.** The adventure feed goes to everyone alike (ADR-0013), so nothing private may be in it:
- A first submit appends `action_submitted` with the character's name and no text. Edits append nothing.
- The author reads their own action through `GET /api/adventures/{id}/round`, which answers per user.
- The command that starts the DM turn appends `dm_turn_started` with every action of the round, holding back included. From then on everyone may read them, and replay shows them above the turn.

A submit names the round it is written for, and so does the host's force. An edit that arrives after its round's DM turn started is refused (`dm_turn_started`) instead of landing in the next round as that round's first action. A force from a page that has not caught up yet is refused the same way, instead of starting a round nobody could act in.

**The DM turn starts inside a command, and is written outside it.** The submit that completes the round, or the host's `POST …/turn`, records the holding-back rows, adds the attempt and appends `dm_turn_started` in one transaction. Still inside the command it reads what the prompt is built from (settings, the campaign bible as it is now, the player characters, recent rounds). Then it hands the attempt to background work. That work is shared with the opening (`DmWork`): an interactive LLM job, `DmMaxTokens`, the call timeout counted from the queue's exit, a fresh live key per attempt, the result stored with its feed event by a new command, cancelled by finish and delete, not by pause.

**A failed DM turn waits for the host.** The attempt is recorded as failed with its error code, together with a `dm_turn_failed` event that ends its live text. This includes anything that goes wrong after the attempt was committed and before or while its prompt is built (`server_error`), so no attempt stays pending without work behind it. A turn that failed because its provider was deleted can go on once the host picks another provider, which the host may do while the adventure is Active or Paused. The round stays failed and its actions stay final. The host's control that starts the DM turn now also starts it again, as a new attempt at the same round.
- We chose this over reopening the player phase: the actions were already revealed, and changing them afterwards would break the event log's promise.
- #11 (ADR-0018) retries a transient failure once by itself before the turn fails, shows players "the DM is lost in thought", and makes this control the host's Retry: the same endpoint and path, refused while Paused like starting a turn.
- A turn cut short by a restart is recorded the same way (`interrupted`), so no round waits for work that died with the process.

**The prompt alternates players and DM, and always fits.** After the opening's system message, each recent round is a user message (its actions, or the opening's request for round 0) followed by the DM turn as an assistant message. The last message is this round's actions, naming who holds back, and the instruction.
- Each action is its own `<action character="…">` element inside the `<player-actions>` fence. Angle brackets and double quotes in names and text become look-alikes, so player text can neither close the fence nor fake another character's element.
- The prompt fits the provider's context size less the reply reserve (`DmMaxTokens`, at most a quarter of the context, which is also what the call asks for), by a fixed estimate of 3.2 characters per token in English and 2.7 in German (docs/research/local-llm-servers.md §5), counted in code points.
- The campaign bible and the character sheets each get at most a quarter of that budget in the prompt and are cut with the marker beyond it. A sheet lists name, concept and its game state (attributes, HP, conditions, inventory) before appearance and background, so a cut from the end takes the background first, then the appearance, and keeps the game state; the rest of the system message is never shortened. Without these caps a long bible, or any 4k-context model, used up the whole budget, and every action and the newest DM turn shrank to the bare marker: the turn succeeded and the actions became final although the DM never saw them.
- The newest past round always goes in. Older rounds give way first. Then this round's actions are cut to equal shares with a visible marker, and the newest DM turn is cut from its start only as a last resort (spec §6).
- If that cannot leave a usable prompt (too little room, or an action or the newest DM turn under 100 characters), the attempt fails with `context_too_small` before any call. The host can pick a provider with a larger context or shorten the bible, and start it again.
- An action can be up to 20,000 characters by default, more than a default 8k context holds. Without cutting, one long paste made every attempt fail with a context error while the actions were final, and only finishing the adventure helped. Cutting in the prompt keeps the round playable, the event log keeps the whole text, and the author sees roughly how much the DM reads while writing. That figure is worked out as if the bible filled its share and rounded down to a hundred, so it tells players nothing about the secret bible. Condensed actions (#23, ADR-0016) now come first; the cut stays as their fallback. Real budgets and per-model calibration come with #19.

OOC chat never reaches the prompt: it lives only in the feed.

## Consequences

- A round's actions are only visible to the others once its DM turn starts. If the adventure is finished during a player phase, that round's actions stay with their authors.
- A character created during a player phase is waited for from then on. A player deleted during it no longer counts. "Everyone has acted" is checked at every submit and edit: if everyone left had already acted, the next submit or edit by any of them starts the turn, or the host does.
- A finished adventure's round reads as `finished`. Actions of a round that was still in its player phase stay hidden from everyone but their authors; the export (#26) follows that.
- The action cap is a server setting (`action_max_length`, default 20,000, 1,000–100,000) that admins change with the other settings. It counts Unicode code points and is checked before the command, against the cleaned text. Submits and edits are rate-limited per user (`GhostQuill:ActionsPerMinute`, default 30).
