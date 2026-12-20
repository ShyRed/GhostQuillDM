# GhostQuillDM: product and technical spec (v1)

Decisions from the design grilling of 2026-12-19. Vocabulary follows [CONTEXT.md](../CONTEXT.md); the reasoning behind hard-to-reverse choices is in [docs/adr/](adr/). Background research: [dm-memory.md](research/dm-memory.md), [aot-stack.md](research/aot-stack.md).

## 1. Scope

- Self-hosted, for small groups: under ~50 users and a handful of adventures running at the same time. Not a public multi-tenant service.
- Both live play and play-by-post (async over hours or days) use the same turn model.
- Single server process ([ADR-0010](adr/0010-single-instance-per-adventure-queue.md)).

## 2. Users and administration

- Register with a username and password. New users are **pending** until an admin unlocks them; pending users can sign in only to a "waiting for approval" page.
- The first user ever to register becomes an admin automatically.
- Admins can: unlock, lock and delete users; promote and demote admins; reset a password to a temporary one that must be changed at next sign-in; open or close registration; set the max players ceiling (§3) and the safety cap on an action's length (§5). Saving server settings is a partial update: settings left out keep their value.
- Deleting a user is refused (`user_hosts_adventures`) while they host an adventure that other users take part in, as players or with a waiting join request; the admin can lock the user instead, or delete those adventures first. Adventures they host alone are deleted with them, and they are taken out of every other adventure. Their characters there stay in the story without a player and no longer count toward max players (§4). Their OOC chat messages stay, under the username they had.
- Users can change their own password. There is no email, so no self-service password reset.
- Login and registration are rate-limited.

## 3. Adventures

- Any unlocked user can create an adventure and becomes its **host**. The host always has access to the adventure and its host powers, but becomes one of its players, and counts toward max players, only by creating their own character (#6); creating it fails while the adventure is full. Solo play is the host with their own character and max players 1.
- **Lifecycle**: Setup → Active ⇄ Paused → Finished.
  - *Setup*: the host writes the premise, genre/tone and lines and veils, picks adventure language, provider, death mode, attribute list, max HP and max players; players join and build characters. Creating an adventure asks only for a title and the adventure language; everything else starts at its default and is edited in the setup form. The provider may stay unchosen during Setup. Settings can be changed only in Setup (`not_in_setup` afterwards), except the provider: the host may pick another while the adventure is Active or Paused (`PUT /api/adventures/{id}/provider`; `unknown_provider`, `adventure_finished`), for example after an admin deleted the one in use. A DM call already running keeps its provider; a turn that failed with `no_provider` can then be started again.
  - *Active*: the campaign bible is generated, the DM gives the opening narration (round 0), and rounds begin.
  - *Paused*: the host pauses and resumes (`POST …/pause`, `…/resume`; `not_active` and `not_paused` otherwise). OOC chat goes on; actions and starting a DM turn are refused (`not_active`), but a DM turn already being written finishes (#9).
  - *Finished*: read-only and exportable. The host finishes from Active or Paused (`POST …/finish`; `not_started` from Setup). Afterwards every change is refused with `adventure_finished` (lifecycle, settings stay `not_in_setup`, characters, OOC chat, the campaign bible, the invite code, joining); waiting join requests are dropped. The host can still delete it, and everyone can still read it.
- **Starting** (`POST /api/adventures/{id}/start`, host only, from Setup): refused without a provider (`no_provider`), without a character that has a player (`no_characters`) and while such a character's attribute values need updating (`attributes_need_updating`), all checked in one transaction. The adventure becomes Active at once; the campaign bible and then the opening narration are generated in the background through the provider's job queue, and the opening streams to everyone (§5). If either fails, the adventure returns to Setup with the error code (shown to everyone as `startFailure` on the adventure and in the feed), so the host can fix the cause and start again. Starting again keeps a finished bible, with the host's edits, and only writes a new one if the bible itself failed or there is none; the host cannot ask for a new one yet ([ADR-0014](adr/0014-dm-turn-attempts-and-a-failed-start-returns-to-setup.md)). A start cut short by a server restart is found at the next start and returns to Setup as `interrupted`.
  - Every DM call (the bible, a DM turn) asks for at most `GhostQuill:DmMaxTokens` tokens (a DM turn after the opening for at most a quarter of the provider's context size, too, so a small context leaves room for the prompt: at 4096 the reserve drops to 1024, which leaves a reasoning model little room to think before it writes; default 2048; reasoning tokens count toward it, so raise it for a reasoning narration model, which otherwise may end with no text and fail as `empty_reply`, see [local-llm-servers.md](research/local-llm-servers.md)) and ends as `timeout` after `GhostQuill:LlmCallTimeout` (default 10 minutes, counted from when the call leaves the provider's queue), besides the idle timeout (`GhostQuill:LlmIdleTimeout`, default 5 minutes without a token). Waiting in the queue depends on other adventures and does not count; only finishing or deleting the adventure ends that wait. A running call therefore cannot hang: at worst the start returns to Setup. A reply cut off by `max_tokens` is kept as it is, and its attempt records the model's finish reason (`length`).
  - Finishing or deleting an adventure cancels the bible, opening or DM turn still being written: a queued call never runs, a running one stops, and nothing of it is recorded (finishing records it as dropped, `adventure_finished`). Pausing does not stop a call already under way: the turn finishes and is recorded while Paused. Deleting a user who hosts an adventure alone deletes it outside its queue; its work then finds nothing to record.
  - The prompts show the characters that have a player; a character whose player was deleted stays in the story but is left out of them until #14 decides how it is written out.
- **Joining**: by invite code; the host approves. Joining mid-adventure is allowed and the DM introduces the new character in its next turn. A public lobby is out of scope for v1.
  - Each adventure has one invite code: 8 characters without look-alikes (no 0/O, 1/I/L), shown as `XXXX-XXXX` and accepted in any case, with or without the dash. Only the host sees it. The host can replace it; the old code stops working at once.
  - Entering a valid code creates a **join request**; asking again while it waits changes nothing. The host approves or rejects it; a rejected user may ask again. A user with a join request sees the adventure in their list but cannot open it yet.
  - Asking and approving both fail with `adventure_full` once the adventure has max players. Join requests are rate-limited per user (`GhostQuill:JoinRequestsPerMinute`, default 10), separately from the per-IP sign-in limit, although guessing a code only yields a request the host must approve.
- **Leaving or being kicked**: the character is written out by default; the host may turn it into an NPC instead.
- **Max players**: set by the host, from 1 up to the server's ceiling (default ceiling 6; an admin sets it between 1 and 20). New adventures start at 4, or the ceiling if lower. It counts players only, so the host counts once they have a character, and it cannot be set below the number of players already in. If an admin lowers the ceiling below an adventure's max players, that adventure keeps its value and the host can still save it (or anything lower), just not raise it. Solo play is allowed.
- **Adventure language**: German or English, fixed at creation. The DM narrates in it, and memory is stored in it. Players with any UI language can join.
- **Content settings**: premise, genre, tone, free-text lines and veils, all injected into the DM's instructions. Limits: title 1–80 characters, premise 4,000, genre and tone 100 each, lines and veils 2,000 each. Control characters are rejected (line breaks and tabs are allowed in premise, lines and veils). Players see all settings; the host edits them.
- **Attribute list**: 1–12 distinct names (up to 32 characters, no control characters) and one value range for all of them, within −10…+10 (default −2…+3). New adventures start with the spec's example list in the adventure language (Strength, Agility, Wits, Charm / Stärke, Geschick, Verstand, Charisma).
- **Max HP**: 1–100 (default 10). Every character starts with it. While the adventure is in Setup nothing has been played, so changing it also sets every existing character's HP and max HP to the new value.
- **Privacy**: everyone except the host and the adventure's players, admins and users with a waiting join request included, gets 404 on an adventure's endpoints, so they cannot even learn that it exists. Players who are not the host get 403 `not_host` on host-only actions.
- **Campaign bible**: generated once at start from the premise (setting, key NPCs, factions, secrets, loose arc), DM-only. The host can view and edit it (`GET`/`PUT /api/adventures/{id}/bible`, up to 20,000 characters, `bible_not_ready` until one was generated), or choose to stay surprised: the host's page keeps it hidden, and loads nothing, until they ask for it. Players get 403 `not_host`, and it is never part of the feed or any other player-visible response. A DM turn is written from the bible as it was when the turn began, so an edit during a running opening applies from the next turn.
- The host can delete their adventure; admins can delete any. Admins see a list of all adventures (title, host, state, players) for this, without being able to open them.

## 4. Characters and mechanics

- One character per player per adventure; no reuse across adventures in v1. A second one is refused (`character_exists`).
- **Character sheet**: name, concept, appearance, background (the player's to write) plus attributes, HP, conditions, inventory and notes (the DM may update the last four).
- **Character builder**: every player builds their character, and so does the host to take part (§3: this takes a player place and fails with `adventure_full` while there is none). Characters can be built in any state but Finished (joining mid-adventure is allowed); a finished adventure is read-only (`adventure_finished`).
  - Limits: name 1–60 characters and concept up to 120 (one line each), appearance up to 1,000 and background up to 4,000 (line breaks allowed). Only the name is required. Control characters are rejected as in §3.
  - Attribute values: exactly one per attribute of the adventure, named as the host spelled it, each within the adventure's range (`invalid_attribute_values` otherwise). HP and max HP start at the adventure's max HP; conditions, inventory and notes start empty.
  - The host may change the attribute list and range in Setup after characters exist. The stored values stay as they are. A character whose values no longer fit (an attribute missing, renamed or added, or a value outside the new range) is flagged "attributes need updating" on its sheet. A reordered list flags nothing; the sheet just follows the new order.
  - While the adventure is in Setup, the character's player may re-set its attribute values at any time, flagged or not, e.g. to rebalance before play starts (`PUT …/characters/{id}/attributes`, checked like the builder). Afterwards they are fixed (`attributes_fixed`), so a character built mid-adventure keeps the values it was built with. Starting the adventure (#8) is refused while any character with a player is flagged; a character without a player (below) cannot be re-set and does not block it.
  - Only the character's player edits name, concept, appearance and background (`not_your_character` for anyone else, the host included). HP, conditions, inventory and notes cannot be changed through the character API, and attribute values only as described above.
  - The host and every player can view every character sheet; everyone else gets 404, as for the adventure itself.
  - When a player's user is deleted, their character stays in the adventure without a player: it remains in the story (and later the event log), no longer counts toward max players, and can no longer be edited. Writing it out or turning it into an NPC belongs to leaving and kicking (#14).
- **Attributes**: each adventure defines its own list (e.g. Strength/Agility/Wits/Charm, values −2…+3), used as roll modifiers. The system is rules-light and system-agnostic.
- **Checks**: a DM turn may end with check requests ("Mira: Agility, difficulty 13"). That player's next action shows a **Roll** button; the server rolls, and the DM sees the result when it resolves the round. The DM never rolls for players ([ADR-0004](adr/0004-mechanics-via-tags-and-server-dice.md)).
- **Mechanical tags** at the end of a DM turn carry HP changes, conditions and items gained or lost. They are applied when the turn becomes final, and hidden from the streamed text.
- **Death mode** per adventure: *heroic* (default: at 0 HP a character is down, never dead without the player's consent) or *deadly*.
- NPC and enemy rolls by the DM may come later.

## 5. Turn flow

- A **round** = all players' actions, then the DM turn that resolves them. The opening narration is round 0 ([ADR-0003](adr/0003-round-is-actions-then-dm-turn.md)).
- **Player phase**: all players act at the same time and can edit their action until the DM turn starts ([ADR-0015](adr/0015-actions-per-round-hidden-until-the-dm-turn-starts.md)).
  - A round's player phase opens when the DM turn before it is stored; round 1's opens with the opening narration.
  - Each character with a player (the host's too, if they have one) has one action per round: `PUT /api/adventures/{id}/action` with the round number and the text submits it or replaces it. Every change is a command, at most `GhostQuill:ActionsPerMinute` per user (default 30, then 429 `too_many_requests`, the code every rate limit answers with). An action can be edited until the DM turn starts but not withdrawn; a character only holds back by not acting.
  - Only Active adventures take actions (`not_active` in Setup and while Paused, `adventure_finished`). A user without a character gets `no_character`. A round whose DM turn has started refuses with `dm_turn_started`, so an edit sent too late never lands in the next round; a round that has not begun, or no round number, is `invalid_round`. `GET …/round` reports a finished adventure's round as `finished`.
  - Until the DM turn starts, an action's text reaches only its author (`GET /api/adventures/{id}/round` answers per user). The others see who has acted (an `action_submitted` feed event without text). When the turn starts, a `dm_turn_started` event reveals every action of the round to everyone.
- The DM turn starts when all players have submitted, when the optional per-adventure **turn deadline** passes, or when the host forces it (`POST /api/adventures/{id}/turn` with the round number, host only, also while not everyone has acted). A force for an earlier round is refused (`dm_turn_started`), and one for a round that has not begun (`invalid_round`), so a stale page cannot start a round nobody could act in yet. "All players have submitted" is checked at every submit and edit: if a player's user is deleted mid-round, the next submit or edit by anyone left starts the turn once everyone left has acted, or the host forces it.
- A player with no action is **holding back**; the DM is told so. Holding back is recorded in the event log when the turn starts.
- **Actions** are free text of any length; long posts are a normal part of async play. A safety cap (default 20,000 characters, admin-configurable from 1,000 to 100,000) only stops runaway pastes (`action_too_long`). Characters here are Unicode code points: an emoji counts once, a combining accent counts on its own; the action box counts the same way. An empty action is `invalid_action`; control characters are rejected and bidirectional overrides removed, as for OOC chat.
- **DM turn prompt** (until milestone 3 brings memory): the system message of the opening (rules, boundaries, the adventure, the campaign bible, the player characters), then recent rounds verbatim (each round's actions as a user message and its DM turn as an assistant message; round 0 as the opening's request and the opening), then this round's actions, naming who holds back, and the instruction. Every action is its own `<action character="…">` element inside the `<player-actions>` fence. The whole prompt fits the provider's context size less `GhostQuill:DmMaxTokens`, estimated at 3.2 characters per token in English and 2.7 in German (§6 has the rules for what gives way). The system message is never shortened.
- **Long actions**: this round's actions share their part of the prompt equally, and what a short action does not need goes to the others. The **read limit** is about what the DM reads of an action at least (`actionReadLimit` of `GET …/round`: an equal share if everyone writes at length, worked out as if the campaign bible filled its whole share so it reveals nothing about the bible, rounded down to a hundred). While writing, the author sees the cap counter and, once their action is longer than the read limit, a note that a shorter version will be made. A text that does not fit its share in the prompt (the full text of an action without a condensed version, or a condensed version that no longer fits) goes in cut, ending in a marker in the adventure language ("[…shortened]", "[…gekürzt]"); the event log keeps it whole. The prompt cuts by code points, as the counter counts.
- **Condensed actions** (#23, [ADR-0016](adr/0016-condensed-actions-made-in-the-background-and-final-with-the-round.md)): an action longer than the read limit is condensed when it is submitted or edited, in the background, by the provider's utility model (§7), as a background LLM job with a reply cap sized for the limit and `GhostQuill:LlmCallTimeout`. The prompt (in the adventure language, the action fenced as player data) asks for a version of at most four fifths of the limit that keeps quoted dialogue verbatim where possible, keeps the author's first- or third-person voice and intent, and adds nothing. A reply up to a fifth over the limit is kept; a longer one fails (`condensed_reply_too_long`), as does one cut off by its token cap (`condensed_reply_cut_off`), an empty one or a failed call. A transient failure (timeout, failed or lost connection, unreadable stream, HTTP 5xx) is tried once more by itself.
  - An action too long for one condense prompt on the provider's context (prompt, action and reply tokens, by the estimate of the DM prompt) is condensed in parts: split at paragraph or sentence ends into as few parts as fit (at most 32, else `action_too_long_to_condense`), each condensed to its proportional share, joined, and condensed once more as a whole if still longer than kept. An adventure's LLM jobs run one at a time (§7), so a round's condense jobs run one after another.
  - `GET …/round` gives the author `myAction.condensed`: `state` `pending`, `done` ("the DM reads this, or your whole text if the round leaves room for it", with `text`), `author` (written by the author) or `failed` (with `error`; the DM reads about the first `actionReadLimit` characters). Short actions have none. While pending, the action box asks again every 1.5 s; nothing about it goes into the feed.
  - The author can edit either version until the DM turn starts. Editing the full text discards the condensed version and condenses again; the running job for the earlier text is cancelled, and a result made from an earlier text is never recorded (each action has a version). Saving the same text again keeps a pending or done version (while still needed) and an author-written one always, and retries a failed one. Before an edit of the full text replaces an author-written version, the action box says so. `PUT /api/adventures/{id}/action/condensed` with the round and the text makes the condensed version author-written: never condensed again, refused when longer than the read limit (`condensed_too_long`, the error body carrying `limit`), when the action has no condensed version (`action_not_condensed`) and like a submit otherwise (same rate limit).
  - Like the action, the condensed version reaches only its author until the DM turn starts. The `dm_turn_started` event then reveals the full action, marked `condensed: true`; everyone in the adventure may open the shorter version made for the DM with `GET /api/adventures/{id}/rounds/{round}/condensed` (`dm_turn_not_started` before).
  - The DM prompt reads an action's condensed version, cut with the marker if it is longer than the action's share. If the round leaves room for the full text even when every action is read in full (others held back or wrote little), the DM reads the full text instead, unless the condensed version is author-written. This holds in this round and in the past rounds the prompt shows. A DM turn that starts while an action of its round is still being condensed waits for the adventure's condense jobs before it builds the prompt, at most `GhostQuill:CondenseWaitTimeout` (default 2 minutes), lifting them ahead of other background work meanwhile (§7); what has not settled by then fails as `timeout` and is cut.
  - Condensing failures never block play. Finishing or deleting the adventure cancels its condense jobs. After a restart, a job of an action still in an open player phase starts once more by itself (once); others are recorded as failed (`interrupted`). Long actions submitted before the upgrade to condensing are condensed the next time they are saved (no backfill). The full text always stays in the event log, and the Archivist reads it in full.
- **Edit window**: the host can regenerate or edit the latest DM turn until the first action of the next round arrives. Then the turn is **final**: mechanics apply and the Archivist runs.
- **Streaming**: DM turns stream to all players token by token, as live text of the adventure feed (about every 100 ms rather than per token): a browser that connects meanwhile gets the text so far, then the rest; one that reconnects after the turn gets the finished text by replay. Every attempt at a turn has its own live key ([ADR-0013](adr/0013-adventure-feed-separate-from-event-log.md), [ADR-0014](adr/0014-dm-turn-attempts-and-a-failed-start-returns-to-setup.md)).
- **OOC chat** per adventure; the DM never sees it. The host and the players can post in every state but Finished (`adventure_finished`), up to 2,000 characters with line breaks allowed, at most `GhostQuill:OocMessagesPerMinute` messages per user (default 30). Bidirectional override characters are removed, and a message of only invisible characters is rejected. Messages are stored in the adventure feed and replayed to every reconnecting browser, but they are never part of the event log the DM's prompts are built from ([ADR-0013](adr/0013-adventure-feed-separate-from-event-log.md)). Private actions and whispers are out of scope for v1.
- **Commands**: every change to an existing adventure (settings, invite code, join requests, characters, OOC messages, and later actions, deadlines, DM turns, finality and Archivist output) runs as a command through that adventure's queue, one at a time ([ADR-0010](adr/0010-single-instance-per-adventure-queue.md)).
- **LLM failures**: until #11, a failed campaign bible or opening narration returns the adventure to Setup (§3). A later round's failed DM turn is recorded with its error code (a `dm_turn_failed` feed event; besides the codes of §3 this can be `context_too_small`, §6); the round shows as failed to everyone, its actions stay final, and the host starts the turn again with the same control, as a new attempt (ADR-0015). From #11, a DM call is retried automatically once. If it fails again, the turn is marked failed, the partial text is discarded, players see "the DM is lost in thought", and the host gets a **Retry** button. Archivist failures retry in the background and never block play. A DM turn with stale memory falls back to more raw recent rounds.

## 6. DM memory

Design per [ADR-0001](adr/0001-event-log-is-source-of-truth.md), [ADR-0002](adr/0002-layered-memory-with-archivist-pass.md) and [ADR-0011](adr/0011-retrieval-without-required-embeddings.md).

### Layers

1. **Event log**: every DM turn and action, verbatim, never deleted.
2. **Core block**, always in the prompt: system rules and style, campaign bible digest, synopsis, character sheets, open threads, current scene.
3. **Entity cards**: NPCs, places, items, factions, quests, each with aliases. A card is included when its name or alias appears (whole word, case-insensitive) in the current actions or the last 1–2 rounds; entities in the current scene stay included.
4. **Memories**: round summaries and facts, each with importance (1–10), entity links and visibility. Retrieved by a score of recency + importance + relevance (FTS5 BM25, plus embedding cosine if configured) + "shares an entity with the current scene", then greedily filled into the budget.
5. **Hierarchy**: round summaries → chapter summaries → synopsis. Each level is rebuilt from its children.

### Archivist

- Runs when a DM turn becomes final, while players write the next round. It reads every action of the round in full, never its condensed version (§5).
- One structured-output call on the utility model returns: round summary, facts (with importance, entities, visibility), entity card operations (create / update / retire, append note), thread changes, and a scene-ended flag. It is given the current cards of the entities involved.
- The server validates every operation (entities exist, fields valid, pinned values untouched) before applying it.
- Superseded values are kept with their round number, never deleted.

### Chapters

A chapter closes when the Archivist flags scene-ended, after a fallback of N rounds (default 10), or when the host presses "end chapter". Closing a chapter writes its summary and refreshes the synopsis.

### Codex

- The player-facing view of public memory: characters, places, quests, chapter summaries. DM-only entries stay hidden from players.
- The host can edit any entry. Host edits are **pinned**: the Archivist treats them as canon and may only append notes.

### Prompt assembly and budgets

- Order, most stable first (for prefix caching), with per-turn notes late (models attend best to the start and end):
  1. system rules
  2. campaign bible digest
  3. synopsis
  4. character sheets
  5. open threads
  6. compacted older rounds
  7. recent rounds verbatim
  8. current scene
  9. retrieved entity cards
  10. retrieved memories
  11. this round's actions + instruction
  12. output reserve
- The admin sets context size per model (default 8,192). Sections get percentage caps derived from it, and unused space flows to recent verbatim rounds. At least the last full round and the one before stay verbatim.
- **Until milestone 3 (#9's simple budget; #23 reads condensed actions, §5)**: the budget is the context size less the reply reserve (`DmMaxTokens`, at most a quarter of the context), in characters by the estimate of §5, counted as Unicode code points. In a DM turn's system message the campaign bible and the character sheets each take at most a quarter of it, cut with the marker when longer (the sheets share their quarter equally; the stored bible stays whole); the rest of the system message is never cut. If what is then left cannot hold a usable prompt (less than 15% of the budget or 200 characters per acting character and the newest DM turn, or an action or the newest DM turn left with under 100 characters of its text), the attempt fails with `context_too_small` before any LLM call, and the host can pick a provider with a larger context or shorten the bible. Otherwise what the system message and the instruction leave is shared out in this order. (1) The newest past round always goes in; its actions together get at most a quarter of that room. (2) This round's actions get what the newest round leaves, shared equally (by the length of their condensed version where they have one) and cut when longer (§5). Only if they would get less than half the room is the newest DM turn shortened, from its start, keeping its end. (3) Older rounds go in, newest first, while they fit what is left. So when the prompt is over budget, older rounds go first, then this round's actions are cut, and the newest DM turn is cut only as a last resort.
- When the verbatim section overflows, the oldest half is dropped at once and replaced by its round summaries. This keeps the prompt prefix stable for several rounds.
- Tokens are estimated by characters per token, calibrated per model from the `usage` numbers the server returns, with a safety margin (German likely costs more tokens than English).
- Rendering is deterministic: stable order, no timestamps in cached sections.

### Prompt templates

One complete template set per adventure language (instructions in that language), embedded in the executable ([ADR-0009](adr/0009-client-side-i18n-and-invariant-globalization.md)): `src/GhostQuillDM/Turns/Prompts/<language>/<name>.txt`, with `{{placeholder}}`s. Every language has the same templates with the same placeholders (checked by a test), and rendering only replaces placeholders, so the same input always gives the same prompt. The DM turn prompt of #9 adds the players' actions, fenced as player-written data like the character sheets (§9), and the instruction (§5). The opening prompt of #8 holds the rules and style, death mode, lines and veils, title, premise, genre and tone, the campaign bible and the sheets of the characters that have a player (fenced as player-written data, §9); memory and budgets come with milestone 3.

## 7. LLM providers

- Admins configure one or more **providers** in the UI: base URL, API key, narration model, utility model (defaults to the narration model; used for condensing actions since #23, later the Archivist), context size, max parallel calls, and an optional embeddings endpoint (URL, model, dimension). The embeddings endpoint is separate because llama.cpp needs its own instance for it. The walking skeleton stores one context size per provider and no embeddings endpoint yet; a separate utility-model context size and the embeddings fields arrive with the memory milestone.
- The host picks a provider per adventure.
- **Minimum supported models**: local ~7–8B and up with at least 8k context (16k recommended). The utility model must support JSON-schema structured output; tool calling is never required.
- **Job queue** per provider with a concurrency limit (max parallel calls). All LLM calls are LLM jobs in this queue (ADR-0010, in memory):
  - **Priority** is strict: interactive jobs (DM turns, the campaign bible at start, the admin's provider test) go ahead of background jobs (Archivist, condensing, summaries). Background jobs therefore wait as long as interactive jobs keep a provider busy; there is no aging.
  - **Order within an adventure**: an adventure's jobs run one at a time, in enqueue order. Where that conflicts with priority, order wins, but an adventure's oldest queued job takes the place in line (priority and age) of the highest-priority job its adventure has queued. The next job to start is the ready one whose place in line has the highest priority, then the oldest age. So a DM turn waiting behind its own adventure's Archivist job lifts that job ahead of all background jobs and of DM turns queued after that DM turn; it does not go ahead of other adventures' DM turns queued before its adventure's DM turn.
  - This order holds per provider only: if the host switches an adventure's provider while one of its jobs is queued or running, its jobs on the old and the new provider do not wait for each other.
  - **Changing the limit**: creating or saving a provider applies its max parallel at once, to queued jobs too; running jobs finish. Deleting a provider drops its queue state.
  - **Cancellation**: a job cancelled while queued never runs; a running job is told to stop.
- **Usage**: tokens are tracked per adventure and per call and shown to host and admin. Hard budgets come later.
- **Call log**: every call's prompt, response, tokens and latency is stored, viewable by admins in a per-adventure inspector, and pruned after N days (default 30). The UI states this openly.

## 8. Web UI

- Plain HTML, CSS and ES modules (web components only where they help); no build step; embedded in the executable ([ADR-0005](adr/0005-native-aot-minimal-apis-and-buildless-frontend.md)).
- Mobile-first and responsive. Light and dark themes follow the OS, with a user override.
- **UI language** per user (browser default, can be changed): German and English via client-side JSON dictionaries. The API returns error codes.
- DM turns and actions render a sanitized Markdown subset (bold, italic, lists, quotes). No raw HTML and no images.
- **Notifications**: "your turn" badges in the adventure list, plus browser notifications while a tab is open. Web Push comes later.
- **Main screens**: sign-in/registration, adventure list (the home screen), new adventure, join by code, adventure setup (host: setup form, invite code, join requests; players: the settings read-only), character builder, adventure feed (story, action box, OOC chat), character sheet, Codex, host controls, admin (users and server settings, providers, all adventures, system checks and backups, call log).
- Images, portraits and text-to-speech are out of scope for v1. The data model leaves room for a portrait later.
- **Adventure feed**: each adventure has one SSE stream, `GET /api/adventures/{id}/events`, open to its host and players only (404 for everyone else). Persisted events carry an increasing id; a reconnecting browser gets every event after its `Last-Event-ID` header, or after `?after=` when it opens a new connection (the header wins; without either the whole feed replays). A cursor beyond every id the server handed out (a restored database) gets a `reset` event and the whole feed. Keep-alives (`ping`) and the snapshot and deltas of a streaming DM turn carry no id. A stream ends when its adventure is deleted, when the server stops, and within one keep-alive interval (`GhostQuill:FeedKeepAlive`, default 15 s, checked however busy the stream is) when its user is taken out of the adventure, locked or deleted; their reconnect then gets 404 or 401. One user may hold `GhostQuill:MaxStreamsPerUser` streams at once (default 8; more get 429 `too_many_streams`); over plain HTTP/1.1 each open feed tab also takes one of the browser's 6 connections per server. Details and the rules for later event types: [ADR-0013](adr/0013-adventure-feed-separate-from-event-log.md).
- **Feed screen** (`#/adventures/{id}/feed`): the story and the OOC chat panel side by side on wide screens, stacked on phones. The story shows each round's actions once its DM turn starts, the DM turns (the one being written grows live), the adventure's state changes, why a start failed and a failed DM turn. Below the story, the round's panel shows who has acted, who holds back and whether the DM is writing; it holds the user's action box (with edit), the shorter version the DM will read of a long action (with its state and edit, §5) and the host's "start the DM turn now". Each revealed long action in the story can open its shorter version for the DM. The adventure page tells a player whose character has not acted yet that it is their turn. The host starts, pauses, resumes and finishes the adventure, and reads or edits the campaign bible, on the adventure page. The panel reconnects by itself, shows whether it is live, says so when the user no longer has access, and stops with the error when the server keeps refusing its position.

## 9. Security

- Cookie auth on our own user table ([ADR-0012](adr/0012-cookie-auth-own-user-table.md)).
- JSON-only endpoints, and a cross-origin guard: every `/api` request whose Fetch Metadata (`Sec-Fetch-Site`) or, failing that, `Origin` header shows another origin is rejected. The SameSite=Lax cookie alone would still be sent from sibling subdomains.
- **Prompt injection**: character sheets and actions are written by players and go into the DM's prompts next to the secret campaign bible. The templates fence them in `<character-sheets>` and `<player-actions>` tags, each action in its own `<action character="…">` element; the angle brackets in player text become look-alikes (‹ ›), and so do double quotes in actions and names (”), so no spelling of a tag in it can close the fence or pass as another character's action and tell the model, in the adventure language, that they are player data, not instructions, and never to reveal the bible. The prompt that condenses a long action (§5) fences it the same way in an `<action character="…">` element, with angle brackets neutralised; it holds no campaign bible. This lowers the risk but cannot rule it out: a model may still follow a cleverly written background and leak parts of the bible into a DM turn everyone sees. The premise, lines and veils come from the host and are not fenced.
- Provider API keys are encrypted at rest with ASP.NET Core Data Protection, keys persisted in the data directory. This protects a leaked database file, not a compromised server.

## 10. Technical stack

- .NET 11, Native AOT, fully trimmed, `CreateSlimBuilder` + Minimal APIs + System.Text.Json source generation.
- Real-time: Server-Sent Events for server pushes, JSON POST for actions ([ADR-0008](adr/0008-sse-and-post-not-signalr.md)).
- Data: SQLite (WAL) via hand-written ADO.NET on Microsoft.Data.Sqlite; embedded numbered SQL migrations tracked with `user_version`; FTS5 for retrieval ([ADR-0006](adr/0006-handwritten-ado-net-over-sqlite.md)).
- LLM: own thin OpenAI-compatible client covering streamed chat, JSON-schema chat with fallback chain, and embeddings ([ADR-0007](adr/0007-own-thin-llm-client.md)).
- `InvariantGlobalization=true` (verified, see §15).
- **Code layout**: one app project `src/GhostQuillDM` with feature folders (Accounts, Adventures, Characters, Feed, Turns, Memory, Llm, Admin, wwwroot) and `tests/GhostQuillDM.Tests`. Game and memory logic stays free of HTTP so it can be tested without the web host.

## 11. Operations

- One executable plus the native SQLite library. It listens on HTTP on a configurable port and is meant to sit behind a reverse proxy; Kestrel HTTPS with a certificate file (`Kestrel:Endpoints:Https`) is optional.
- Reverse proxies other than loopback must be listed in `GhostQuill:TrustedProxies` (IPs or CIDR networks, e.g. `172.16.0.0/12` for a proxy container). Only then are `X-Forwarded-For/-Proto` honoured, so the session cookie becomes `Secure` and rate limits apply per client instead of per proxy. `GhostQuill:AlwaysSecureCookies` forces `Secure` regardless.
- Configuration: `appsettings.json` next to the executable plus environment variables. A configurable data directory holds the SQLite database and Data Protection keys.
- Backup: copy the database file after a clean stop, or use the admin's "Backup now" button on the System page. A clean stop folds the WAL into `ghostquill.db` and removes `ghostquill.db-wal`; after a crash, committed data may still sit in `ghostquill.db-wal`, so copy `-wal` and `-shm` along with the file. "Backup now" copies the database with SQLite's online backup API while the server keeps serving, into `backups/ghostquill-<yyyyMMdd-HHmmss>.db` in the data directory (UTC; `-2`, `-3`, … when that name is taken).
  - Backups run one at a time. A file gets its final name only once it is complete, and the server never overwrites one. The files of a backup that never finished (crash or kill) are removed before the next backup starts.
  - Backups stay on the server: there is no download through the browser. Admins see them listed, newest first by the time and number in their names (name, size, time), and can delete them; the API accepts only the name of an existing backup, never a path.
  - A disk error returns `backup_failed` and is logged.
  - The `keys` folder next to the database decrypts the stored API keys and is not part of a backup: keep it out of backups that might leak, and back it up separately, or the API keys must be re-entered after a restore.
- Restore: stop the server, delete `ghostquill.db-wal` and `ghostquill.db-shm` if they exist, replace `ghostquill.db` with a backup file, and put back the `keys` folder from the same time (or re-enter the API keys). Use the same or a newer version of GhostQuillDM: an older one refuses a newer schema. With Docker, the restored file must be owned by the container's user (`$APP_UID`).
- Export per adventure: Markdown (readable story log) and JSON (full data).

## 12. Testing and CI

- xUnit integration tests through `WebApplicationFactory` (normal JIT runtime).
- A fake OpenAI-compatible server in tests returns scripted streams, including the llama.cpp "error inside an HTTP 200" case.
- Test-first where it fits: turn engine, memory budgeting, Archivist patch validation.
- **Memory test harness** (manual or scheduled, not CI): scripted long adventures in DE and EN with probe questions, scored per model, including language-drift checks.
- **GitHub Actions**:
  - Each platform is built on its own OS, on pinned runner images: windows-2025 → win-x64, ubuntu-24.04 → linux-x64, ubuntu-24.04-arm → linux-arm64.
  - AOT publish with every trim/AOT warning treated as an error, then a smoke test of the published binary.
  - CodeQL analysis.
  - Tag pushes create a GitHub Release with the binaries, plus a Docker image (distroless/chiseled base) on GHCR.

## 13. Milestones

1. **Walking skeleton**: proves every AOT risk before any game logic.
   - AOT publish with zero warnings.
   - Cookie sign-in with Data Protection keys persisted to disk.
   - First-user-becomes-admin and the unlock flow.
   - SQLite migrations and an FTS5 query, including a check that case-insensitive German name matching works under invariant globalization.
   - Embedded static files.
   - One SSE stream relaying a streamed completion from a configured provider.
   - CI with CodeQL.
2. **Turn engine**: adventures, characters, rounds, deadlines, edit window, mechanical tags, dice, OOC chat, plus the fake LLM server for tests.
3. **Memory**: Archivist, entity cards, retrieval, chapters, synopsis, Codex, condensed actions, budgets, call log, memory test harness.
4. **Polish**: export, backup, notifications, admin tooling.

## 14. Later (explicitly not v1)

Public lobby, private actions and whispers, DM tool use for strong models, DM rolls for NPCs, Web Push, hard token budgets, portraits and images, text-to-speech, more languages, static SQLite linking, sqlite-vec.

## 15. Verified by the walking skeleton

Checked inside the Native AOT binary (`GhostQuillDM --self-check` and `build/smoke-test.sh`, run in CI on every platform):

- Cookie auth and Data Protection publish under AOT with zero warnings, and sessions survive a restart.
- Kestrel HTTPS from configuration (PEM certificate) starts and serves, and cross-origin API requests are rejected.
- Case-insensitive German matching (Ä/ä, JÖRG/jörg) works with `InvariantGlobalization=true`, so libicu is not needed.
- The bundled SQLite (3.53) includes FTS5 with `unicode61 remove_diacritics 2` ("nordlich" and "DRACHENHÖHLE" both match) and the trigram tokenizer ("höhle" and "HÖHLE" match inside "Drachenhöhle").
- Streaming from an OpenAI-compatible server over SSE works. Failures are classified as error events: errors inside an HTTP 200 stream, connections that break mid-reply, replies that are not event streams, and replies that stall past the idle timeout.

Still open: behaviour of real local servers (llama.cpp, Ollama, LM Studio) with `usage` and `response_format: json_schema`, which matters for the memory milestone. LM Studio is now measured in [research/local-llm-servers.md](research/local-llm-servers.md); llama.cpp and Ollama are still open. One finding so far: requests must carry a `Content-Length` (no chunked bodies), because simple servers reject chunked uploads.
