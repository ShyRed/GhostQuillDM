# GhostQuillDM

A multiplayer text role-playing platform where an AI plays the Dungeon Master for a group of human players, keeping a long-running adventure consistent through its own memory.

## Language

### People and accounts

**User**:
A person with a login (username and password) on a GhostQuillDM server.
_Avoid_: Account, member

**Pending user**:
A user who has registered but not yet been unlocked by an admin; they can sign in only to see that they are waiting.
_Avoid_: Unverified user, inactive user

**Locked user**:
A user whom an admin has barred from signing in.
_Avoid_: Banned user, disabled user

**Admin**:
A user who manages the server: unlocks, locks and deletes users, configures providers, and sets the server settings. The first user ever to register becomes an admin, and the server always keeps at least one active admin.
_Avoid_: Superuser, owner, moderator

**First steps**:
What leads an admin of a new server to the first adventure with others: add a provider, create an adventure, invite people. The start page lists them until the server has all three or the admin hides the list.
_Avoid_: Onboarding, tutorial, setup (that is an adventure's)

### Adventures and roles

**Adventure**:
One ongoing story played by a group with the DM, from setup to finish.
_Avoid_: Campaign, game, session, room

**Host**:
The user who created an adventure and holds its powers (invite, approve, kick, trigger the DM, regenerate or edit the latest DM turn, edit the Codex). The host is one of the adventure's players only once they create their own character.
_Avoid_: Owner, GM, admin

**Player**:
A user taking part in an adventure through their character. Everyone whose join request was approved is a player, and so is the host once they have a character. A player stops being one by **leaving** or being **kicked** by the host; the host cannot leave (they finish or delete the adventure instead).
_Avoid_: Member, participant

**Group**:
An adventure's players with their characters, and the characters that lost their player; the adventure's page lists them together.
_Avoid_: Party, members

**Kicked**:
Taken out of an adventure by its host. The host may also **block** the user, so they cannot ask to join again until the host clears it.
_Avoid_: Banned, removed

**Max players**:
The most players an adventure allows, counting only current players (the host counts only with a character); set by the host, at most the server's ceiling, which an admin sets. An adventure keeps its number when the ceiling is lowered below it.
_Avoid_: Seats, capacity

**DM**:
The AI Dungeon Master that narrates the world, voices NPCs and resolves the players' actions.
_Avoid_: GM, narrator, bot, AI

**Invite code**:
The code a host shares so others can ask to join an adventure, typed or inside an invite link. Each adventure has one; the host can replace it, and the old one stops working.
_Avoid_: Password, join code

**Invite link**:
The address of the app with an adventure's invite code in it, for the host to send. It only saves typing the code: it leads to the form for a join request, lets nobody in by itself, and stops working together with its code.
_Avoid_: Join link, invitation

**Join request**:
A user's request, made with an invite code, to become a player in an adventure; it waits until the host approves or rejects it.
_Avoid_: Application, invitation

**Adventure language**:
The single language (German or English) an adventure is narrated, summarized and remembered in, fixed at creation.
_Avoid_: Locale (that is a user's UI preference)

**UI language**:
A user's preferred language for the interface, independent of any adventure language.

**Premise**:
The host's short description of what the adventure is about, which seeds everything the DM creates.
_Avoid_: Prompt, scenario

**Story idea**:
A ready-made premise with its genre and tone, in the adventure language, that the host can start from in the setup. Once filled in, it is the host's own text; the adventure does not remember which one it was.
_Avoid_: Template, preset, scenario

**Lines and veils**:
The host's content boundaries for an adventure: lines are never crossed; veils happen off-screen.
_Avoid_: Content filter

**Campaign bible**:
The DM's hidden plan for an adventure (setting, key NPCs, factions, secrets, loose arc), generated from the premise when the adventure starts. Only the host may read and edit it.
_Avoid_: World doc, lore

**Adventure state**:
Where an adventure is in its life: **Setup**, **Active**, **Paused** or **Finished**. A start that fails returns the adventure to Setup.

**Setup step**:
One of the six parts the host's setup is shown in: Basics, Story, Boundaries, Rules, Players and Start, which is a checklist. Steps are only a view of an adventure in Setup: the adventure has no "current step", and any step can be opened at any time.
_Avoid_: Wizard page, phase

**Prompt template**:
One piece of the DM's instructions in one adventure language, with placeholders filled in when a prompt is built; every language has the same set.
_Avoid_: System prompt (that is only one of the messages)

**Draft**:
What a user has typed into a form (a new adventure, a setup step, the campaign bible, a character, a Codex entry, a provider, the server settings, an action or its shorter version, an OOC message, the host's edit of a DM turn) but not saved or sent. It stays in their browser until they save or discard it; the server never sees it. The UI calls it "unsaved changes", or "unsent text" for an action or a message.

### Characters and mechanics

**Character**:
A player's persona in one adventure; each player has exactly one **current** character per adventure. The player who built it is **the character's player**. A character **loses its player** when they leave or are kicked, when their user is deleted, or when they build a new character after its death; it then stays in the event log, written out or as an NPC, and is no longer anyone's current character. Its name is unique in the adventure (ignoring case): mechanical tags find it by name.
_Avoid_: PC, avatar, hero

**Written out**:
A character that lost its player and leaves the story: the DM's next turn is told to write it out, and later prompts no longer show it. The default when a player leaves or is kicked; always so for a dead character.
_Avoid_: Retired, deleted

**NPC conversion**:
The host's choice, when kicking a player or until the DM's next turn after a player left, to keep the character in the story as an NPC instead of writing it out: the DM's next turn is told to voice it from now on, and later prompts list it with its sheet among the former player characters, no longer as a player character.
_Avoid_: Adopting, possessing

**Cast change**:
A character joining, being written out, becoming an NPC, or dying by its player's consent. Each is told to exactly one DM turn: that of the round whose DM turn had not started when it happened. The opening is told none: it shows the cast as it is.

**NPC**:
A person or creature in the story that no player controls; the DM voices them. A character becomes one by NPC conversion. The DM's record of an NPC is an entity card; a character turned into an NPC gets one, linked to it.

**Character sheet**:
A character's name, concept, appearance, background, attributes, HP, conditions, inventory and notes. The first four are the character's player's to write; the DM changes HP, conditions, inventory and notes; the character's player picks the attribute values when building the character and may change them until the adventure starts.

**Character builder**:
Where a player creates their character for an adventure, giving a value for each of its attributes.

**HP**:
A character's hit points. Every character starts at the adventure's **max HP**, which the host sets.
_Avoid_: Health, life points

**Attribute**:
A host-defined numeric trait (e.g. Agility −2…+3) used as a roll modifier; each adventure defines its own list.
_Avoid_: Stat, ability score

**Check request**:
The DM asking a specific character to roll against an attribute and difficulty, with a check tag in its turn. It gives that character's player a Roll in the next round; it must name a character with a player and an attribute of its sheet.
_Avoid_: Skill check prompt

**Roll**:
The server's dice result for a check request, made when the player presses Roll: d20 plus the attribute against the difficulty, a success when the total reaches it. Rolled once per check request; only its player sees it until the round's DM turn starts, which reveals it to everyone and to the DM. It closes the edit window like the round's first action. Never produced by the DM; a check not rolled by then stays unrolled.

**Mechanical tag**:
A structured line at the end of a DM turn that states a game-state change (check request, HP change, condition, item gained or lost) in one fixed format with English keywords, e.g. `[[hp: Mira | -3]]`. Players never see it and cannot write one; it applies to the character it named when the turn was stored, and only when the turn becomes final.
_Avoid_: Command, directive

**Down**:
The state of a character at 0 HP in a heroic adventure: out of action, but not dead without the player's consent. It cannot act or roll and holds back, and the round does not wait for it; it ends when the character is healed, or when its player **lets it die** (confirmed), which makes it dead and tells the DM's next turn.

**Dead**:
The state of a character at 0 HP in a deadly adventure, or one its player let die while Down, for good: it can no longer act and holds back, until its player builds a new character; then it is written out.

**Death mode**:
An adventure's rule for 0 HP: **heroic** (characters go Down) or **deadly** (characters die).

### Play

**Round**:
One cycle of play: the players' actions followed by the DM turn that resolves them. The DM's opening narration is round 0.
_Avoid_: Turn (a turn belongs to one participant)

**DM turn**:
The DM's narration that closes a round.
_Avoid_: DM response, reply

**Attempt**:
One try at writing a round's DM turn: the first generation, an automatic retry, the host's Retry, a regeneration, or the host's edit (their own text, without the DM). The round's DM turn is its newest finished attempt; older finished attempts are **superseded** and stay in the event log as they were. A failed attempt keeps only its error. After a failed attempt the host can retry the round's DM turn; after a failed regeneration the version before it stays the round's DM turn.

**Automatic retry**:
The DM trying a call once more by itself after a transient failure (a stall, a broken connection, an unreadable or empty reply, a provider error, HTTP 5xx, 408 or 429), with the same prompt, after a busy provider's wait; for a DM turn it is a new attempt of the same kind, streamed in place of the failed one. Failures that would repeat (other HTTP 4xx, an exhausted quota, a reply cut off before any text, a call past its time cap) and cancelled work are not retried.
_Avoid_: Auto-regenerate, reroll

**Lost in thought**:
How players see a DM turn that failed (after its automatic retry, or with an error not worth retrying): the round shows no DM turn and waits for the host's **Retry**, a new attempt at the round from the same actions. After a failed regeneration the DM is lost in thought too, but the version before it stays the round's DM turn, and the host's Retry regenerates again.
_Avoid_: Crashed, error state

**Action**:
What one player's character does in a round, written in free text of any length. Its player can edit it until the round's DM turn starts, but not withdraw it. Its text stays with its author until then; then everyone sees every action of the round, and they are final. An action longer than the DM reads gets a condensed action; the event log keeps it whole.
_Avoid_: Move, post, turn

**Player phase**:
The part of a round in which players submit or edit their actions, all at the same time. It opens when the previous DM turn is stored and ends when the round's DM turn starts: once every character with a player has acted, when its turn deadline passes, or when the host starts it.

**Holding back**:
What a character does in a round when their player submitted no action before the DM turn began.
_Avoid_: Skip, pass

**Turn deadline**:
An optional duration per player phase (5 minutes to 14 days) after which the DM turn starts as if the host had started it, which the host sets or clears in any state but Finished. It counts from when the phase opened and stands still while the players cannot act (the adventure is Paused, or the DM turn before is regenerated). When it passes, whoever has not acted holds back; but if nobody has acted, no turn starts: the round's first action starts it. A change applies to the phase under way, counted from its start.
_Avoid_: Timer, timeout, time limit

**Final**:
A DM turn is final once its edit window closes; then it can no longer be regenerated or edited. Only final turns change game state and memory: a turn becoming final gets one **turn final job** per hook (mechanics, the Archivist, the chapters), run in round order and retried until it succeeds or is given up. In an adventure that has no provider, a job that needs one **waits for a provider** instead: its try does not count, and it runs once the host chooses one (in a finished adventure, where the host no longer can, it counts as a failure). A **given-up** job holds back that hook's later rounds until an admin retries it (a fresh budget of tries) or **skips** it: then the later rounds go ahead, and the skipped round's effect never happens (its mechanics are never applied; it has no memory until a rebuild; its chapter close never happens).

**Edit window**:
The period after the latest DM turn (the opening included) during which the host may regenerate or edit it; it closes when the first action or roll of the next round arrives, when the next round's DM turn starts without any action, or when the adventure finishes. While the turn is being regenerated, the next round takes no action.
_Avoid_: Grace period, draft

**Condensed action**:
A shorter version of a long action that the DM reads in place of the original (unless the round leaves room for the whole action and the version is not author-written). The utility model writes it when the action is submitted or edited; its author sees it and may rewrite it (then it is **author-written** and never condensed again), until the DM turn starts. If condensing fails, the DM reads the start of the full action. It belongs to one version of the action's text: editing the text discards it and condenses again.
_Avoid_: Summary (that word is for memory)

**Read limit**:
About how many characters of an action the DM reads at least in a round: its share of the prompt if every character with a player writes at length, worked out from what players may know (not the secret campaign bible or the memory). The DM's prompt always keeps it. An action longer than it is condensed.
_Avoid_: Quota, budget (that is the whole prompt's)

**OOC chat**:
Out-of-character talk between the host and players that the DM never sees. It is part of the adventure feed, never of the event log.
_Avoid_: Table talk, chat log

**Your turn**:
What the adventure list says to a player whose character can act in the open player phase and has not acted yet; a browser that opted in also notifies them when a new DM turn makes it their turn.
_Avoid_: Pending action, to-do

**Needs you**:
What the adventure list says to a host about something only they can resolve: a failed DM turn waiting for their Retry, join requests, or a turn deadline that passed with nobody acting. A DM turn in its edit window is noted quietly but does not need them.
_Avoid_: Alert, warning

**Browser notification**:
A notice the user's browser shows while a tab of the app is open, after the user opted in for that browser: it is their turn, the DM wrote a turn, or (for the host) a DM turn failed. Never about what the user is looking at in any tab (the adventure, or the list with its badges), and never twice for the same news.
_Avoid_: Push notification (that is Web Push, later), alert

**Adventure feed**:
Everything the host and players see happen in an adventure, in order (OOC chat messages, who has acted, the actions revealed when a DM turn starts, DM turns and phase changes), which a browser that lost its connection catches up on.
_Avoid_: Event log (that is the DM's source of truth), timeline, chat log

**Feed event**:
One thing that happens in an adventure feed. A **stored** feed event is kept for good and caught up on after a lost connection; a **live-only** feed event (a keep-alive, or a piece of a DM turn still being written) is only seen by whoever is connected at the time.
_Avoid_: Message, notification

**Story slice**:
The stored feed events of a run of rounds, without the OOC chat and without attempts a later one overtook: what a browser loads instead of the whole adventure feed. A round can be in one once it is **told**, that is, once its DM turn has started.
_Avoid_: Page, chunk, excerpt

**Playing page**:
The page of an adventure where the host and players play: the newest rounds, the current round's panel with the action box, and the OOC chat. A few earlier rounds at a time are added to it on request. It opens at the first round its reader has not read.
_Avoid_: Feed page, chat

**Reading page**:
The page of one chapter, to be read and nothing else: its rounds as the playing page shows them, without the action box, the OOC chat and anything live. Its address names one of the chapter's rounds, never the chapter, so it leads to the same scene also after a rebuild has closed the chapters differently.
_Avoid_: Chapter page, archive, story page

**Reading position**:
The newest round a user has read in an adventure, and which version of its DM turn. What they skipped before it is their **reading gap**. A round is **read** once the end of its DM turn was on their screen; the rounds after the position whose DM turn is written are **unread**, and so is the position's own round while its DM turn is a newer version than the one they saw. It holds on all their devices, only moves forward, and is theirs alone: nobody else ever learns it, the host and the admins included.
_Avoid_: Bookmark, progress, last seen

**Reading gap**:
The rounds before a user's reading position that they still have to catch up on, because the page they read on did not have them: after a long absence it has only the newest ones. There is at most one, and it is as private as the position. Reading closes it from its start; **dismissing** it gives its rounds up. Rounds that were on the page and passed over are no gap.
_Avoid_: Backlog, missed rounds, unread (those are the rounds after the position)

**The story so far**:
The folded card on the playing page with the synopsis and the list of chapters, each leading to its reading page.

**Command**:
One change to an adventure, handled strictly one after another with the adventure's other commands. Changes to a user (locking, deleting) are not commands of the adventures they play in.
_Avoid_: Job (that is LLM work), request

### Memory

**Event log**:
The verbatim, never-deleted record of every DM turn and action; the source of truth that all memory is derived from.
_Avoid_: History, transcript

**Core block**:
The compact memory the DM always sees: rules, campaign bible digest, synopsis, character sheets, open threads and current scene.
_Avoid_: Main memory, system prompt

**Prompt budget**:
How much of the provider's context a DM turn's prompt may fill: the context less the reply's reserve, counted in characters by the model's characters per token. Each section of the prompt has a **cap**, a share of the budget; what a section does not need flows to the recent rounds verbatim, and only what they leave to the campaign bible and the sheets beyond their caps. When a usable prompt cannot be built, the turn fails as "context too small".
_Avoid_: Quota, token limit

**Verbatim window**:
The recent rounds a DM turn's prompt shows as they were played. The last full round and the one before are always in it. When it no longer fits, its oldest rounds are **compacted** at once, at least half of it: replaced by their round summaries, so the start of the prompt stays the same for several rounds. Where it starts, and where the summaries shown start, is kept with each DM turn. A round without a summary (the Archivist has not written one) is never compacted and stays verbatim.
_Avoid_: History, context window

**Current scene**:
Where the story stands now, as the DM's notes for a round show it: the summaries of the open chapter's rounds, those the prompt does not already show; often nothing.
_Avoid_: Location, situation

**Calibration**:
A provider model's measured characters per token in one adventure language, learned from the token counts its server reports for the DM's and the Archivist's calls, kept within a range around the cautious estimate per language, and used, less a margin, to size prompts. Until a model is calibrated, and again after its server refused a prompt as too long, the cautious estimate is used.
_Avoid_: Tokenizer, token count

**Entity card**:
The DM's record of one NPC, place, item, faction or quest: its name and the aliases it can be recognised by, its kind, a description, notes, a visibility and whether it is **active** or **retired** (gone from the story for good). The Archivist creates and changes cards; a character turned into an NPC seeds one. Every value a card had stays with its round, so its state as of any round can be read. A **retired** card takes notes only. The Archivist never gives it another card's or a player character's name; a player character may take its name later, and then the character's mentions never bring the card in (an NPC's seeded card may share another card's name too, and the NPC's name finds it first).
_Avoid_: Lorebook entry, story card, world info

**Alias trigger**:
A card's name or alias appearing in a text as a whole word, ignoring case (umlauts too, but not ß against SS, nor ẞ against ß): how the cards a round involves are found. Compounds and inflected forms are other words and belong in the aliases. An alias has at least three letters and is never a common word or part of a player character's name; a term that is part of a player character's name, or a single common word ("An", "Will"), never triggers.
_Avoid_: Keyword, lore key

**Card note**:
A remark appended to an entity card from one round, with its own visibility; notes are only ever added. A secret change of a public card is kept as a DM-only note.

**Memory**:
A small piece of remembered story: either a round summary or a fact, with an importance score (1–10), a visibility and the entities it concerns, tied to the round it came from. Memory is derived from the event log and can be rebuilt from it.

**Retrieval**:
How a DM turn's prompt finds the memories its round is about. Each memory is scored by how recent it is, its importance, how well it matches the words of the round, and whether it concerns an entity the round brings in. The round's words come from its actions, the newest DM turn and the current scene; umlauts and case are ignored, and parts of compounds are found. In front of them come the **close matches**: for each of the round's actions the few memories (at most three) that match it by itself at least half as well as its best match does, whatever they score, up to a third of the memories' share of the prompt. In a small prompt, where the memories get less than their share, close matches can take all of it. Then the best memories go into the prompt, whole, as many as the memories' share of the prompt holds, less the round summaries the prompt already shows. DM-only memories are retrieved for the DM only. The word matching is retrieval's **search**, which runs over the adventure's own memories only; a provider's optional **embeddings** add how alike each memory and the round are.
_Avoid_: Lookup, RAG, memory search (for the whole of it)

**Fact**:
A single resolved truth about the story, tied to the round it became true (e.g. "the bridge at Eldmoor is destroyed"). The entities it concerns are names; a name links to the entity card it is the name or alias of, also a card made later, and stays a name when no card has it.

**Round summary**:
A few sentences recording what happened in one round. It is public, so it holds only what the characters could know: a sentence that tells a secret is taken out and kept DM-only, and a round with nothing left has no summary.

**Chapter**:
A stretch of rounds forming one scene or episode. Chapter 1 starts with the opening, each later one after the one before it. The rounds after the newest closed chapter are the **open chapter**; it **closes** with a final round once the Archivist has archived it: when the Archivist marked that round as ending a scene (once the chapter has three rounds), when the chapter reached the server's chapter fallback (the opening counts for chapter 1), or when the host **ended the chapter** with it; finishing the adventure ends it with its last final round. The host's "end chapter" ends it with the next round to become final (the turn they just read, while it is in its edit window), and only once the open chapter has a final round. Closing it writes its chapter summary and refreshes the synopsis, in the background; a rebuild closes chapters again.
_Avoid_: Scene, act, session

**Chapter summary**:
A summary of one closed chapter, built from its round summaries, public like them. The DM's prompt shows it in place of its rounds' summaries among the compacted older rounds, when each of them has one.

**Synopsis**:
The whole adventure so far in brief, rebuilt from the chapter summaries each time a chapter closes (the older ones through the synopsis before, when they no longer all fit); every version is kept, the newest is the current one, which the DM always reads (its end, if it is longer than the prompt holds). Public.
_Avoid_: Story summary, recap

**Open thread**:
An unresolved plot line or quest the DM should keep in mind. The Archivist opens, updates and resolves threads; each change is kept in the thread's **history** with its round, never overwritten, and a thread's state is its newest change.
_Avoid_: Quest log, plot hook

**Archivist**:
The background role that, after each final DM turn, turns the round into memories, entity card changes and thread changes, and says whether the round ended a scene; when a chapter closes, it also writes the chapter summary and the synopsis. It reads every action in full, never condensed. The server checks each of its changes and drops the invalid ones; a round with nothing valid is tried again. Play never waits for it long: the DM reads memory, so the next DM turn waits for a pass still under way only up to a short bound, then sets it aside to run after the turn; a turn that does not read memory (switched off) never waits, and a pass gives way to it.
_Avoid_: Summarizer, memory agent

**Archived round**:
A final round the Archivist has recorded: its memories, thread changes and card changes are stored, with whether it ended a scene.

**Rebuild**:
An admin dropping what the Archivist derived from a round and every later round, and having the Archivist go through those rounds again, in order, from the event log, each against the cards and player characters of its round. Cards linked to an NPC or holding pinned values stay, and are derived again from the round that made them. The chapter containing that round and every later one are dropped with the synopses built on them, and closed again in order; pinned ones stay.
_Avoid_: Reindex, refresh

**Visibility**:
Whether a memory, entity card, card note or a change to a card is **public** (players may see it) or **DM-only** (secret).

**Secret guard**:
The server's check that the Archivist's public text does not repeat what is DM-only: what does is taken out of the round summary or off the public card and kept as DM-only memory. A secret stays guarded until its discovery; naming its people, asking about it, denying it or a chance word does not end that. What it took out is not a secret itself, unless it repeats one that is not out yet word for word, but still points to the one it repeats. It is a rule over words and names, not a judgement of meaning.

**Discovery**:
A passage of a later round's narration that tells a secret recorded earlier, by its names and words. The secret guard then lets that round's public memory tell it, and later rounds' too once public memory has told it, or the host has in the description or a public note of a public card. In the round a secret is first recorded it is always kept. One told in quite other words is not recognised, and the host releases it that way, or by making a DM-only card public.

**Codex**:
The player-facing record of an adventure's public memory: the characters, the public entity cards (people, places, items, factions, quests) with their public notes, the chapter summaries and the synopsis. Players never see anything DM-only in it. The host may also show the DM-only entries (cards, notes, threads, facts), or stay surprised, and edits any entry; every edit is pinned.
_Avoid_: Wiki, journal, lore book

**Pinned**:
A value of an entity card's field that the host has set by hand in the Codex (an edit pins the whole card); the Archivist treats it as canon and never changes that field, but may still add notes to the card. A rebuild keeps it, and no other card may take a name the host gave. A chapter summary or the synopsis the host wrote is pinned too: a rebuild keeps a pinned chapter with its rounds, and a pinned synopsis stays the current one, which no refresh replaces. The host may **unpin** an entry, giving it back to the Archivist.
_Avoid_: Locked, frozen

### LLM configuration

**Provider**:
An admin-configured OpenAI-compatible endpoint with its models and settings. Its API key goes only to the server it was entered for: moving the provider to another server without a new key removes it.
_Avoid_: Backend, API

**Narration model**:
The model a provider uses for DM turns.

**Utility model**:
The model a provider uses for background work (Archivist, condensing, summaries); defaults to the narration model. It may have a context size of its own, which its prompts are sized by.

**LLM job**:
One call to a provider's model, waiting its turn in that provider's job queue alongside the provider's other calls. When an admin deletes the provider, its waiting jobs end without being sent, as if their adventure had no provider; a running one may finish.
_Avoid_: Request, task

**Interactive job**:
An LLM job someone is waiting on: a DM turn, the campaign bible while the adventure starts, a DM turn's query embedding, or an admin's provider test. It goes ahead of background jobs.
_Avoid_: Foreground job, urgent job

**Background job**:
An LLM job no one is waiting on (Archivist, condensing, summaries, embedding memories). It yields to interactive jobs, for as long as they keep coming.
_Avoid_: Batch job, async job

**Call log**:
The admin-visible record of every LLM call: its purpose, adventure and models, the full prompt and reply, tokens, timing and outcome. Entries are kept for the admin's **retention** (default 30 days), then pruned; each adventure's token totals stay.
_Avoid_: Audit log

**Usage**:
The tokens LLM calls used, per call, per adventure and per provider, as the server reports them, or an **estimate** (marked as such) when it reports none. The host sees their adventure's totals; admins see every adventure's, each call's, and each provider's over the call log's retention.
_Avoid_: Cost, consumption

**JSON chat**:
An LLM call whose reply is one JSON object matching a schema, used for structured background work (the Archivist). It steps down a **fallback chain** of **JSON modes** (`json_schema`, `json_object`, then none with the schema in the prompt) when the server rejects one, remembers the mode that works per provider and model, and tries once more when the reply does not match the schema. A server that refuses the schema itself gets it once more without its **number bounds** (`minimum`, `maximum`, `maxItems`), in the same mode, which is remembered too; the prompt keeps them, and the check of the reply stays as it was.
_Avoid_: Structured output call, function call

**Token cap**:
The most tokens an LLM call's reply may have, a reasoning model's thinking included. A server that refuses the parameter it is sent in gets the call once more with the other one, which is remembered per provider and model. A reply that reaches it is **cut off**: a DM turn is kept as it is if it has any text, a campaign bible is written once more with a larger cap.
_Avoid_: Token budget (that is the prompt's)

**Embeddings**:
A provider's optional endpoint that turns a memory, or a round's query, into a vector: its model, the vectors' dimension and a prefix scheme. With it, retrieval also scores how alike each memory and the round are (their **cosine**), less than a match of words; without it, or before the memories have vectors of the current model and scheme, retrieval is the search alone. Memories are embedded in the background after they are archived, and those from before the endpoint are **backfilled**; a change of model or scheme makes them be embedded again. A memory the endpoint refuses on its own is skipped for a while, and the others still get their vectors.
_Avoid_: Semantic search, RAG, vector index

**Memory test harness**:
The manual tool that plays scripted long adventures against a provider's models and scores what the DM remembers, per model and adventure language: by probes, by whether a planted secret stays in DM-only memory, and by language drift. Not part of CI.
_Avoid_: Benchmark, eval suite

**Probe**:
A question the memory test harness asks the DM after a round, in a prompt built as the next DM turn's (the same memory, retrieved for the question too), scored by the keywords a right answer names.
_Avoid_: Quiz, test question

**Language drift**:
A DM turn, summary or other memory written in another language than the adventure language.

**Model substitution**:
A provider answering with another model than the one asked for (LM Studio does so for an unknown model id); the call log records the model that answered, and the provider test warns.

### Operations

**Server settings**:
The server-wide values an admin sets on one screen: whether registration is open, the max players ceiling, the safety cap on an action's length, the call log's retention and the chapter fallback (after how many rounds a chapter closes at the latest).
_Avoid_: Config, options (those are the server's startup configuration)

**Last activity**:
When an adventure's newest stored feed event happened, or when it was created if it has none; the admins' list of all adventures shows it and is ordered by it.
_Avoid_: Last played, updated at

**Export**:
One adventure downloaded by its host (or an admin) as two files: the **story** in Markdown, in the adventure language, with only what every player saw (the actions, rolls and DM turns of each round whose DM turn has started, under chapter headings), and the **data** in JSON, with everything the host may read (the campaign bible, the whole event log, the memory with its secrets, the feed with the OOC chat), in a versioned format. Neither holds an action nobody else has seen yet, anything derived and rebuilt (the memory index, vectors), or anyone's credentials.
_Avoid_: Backup (that is the whole server's database), dump, download

**Backup**:
A consistent copy of the server's database that an admin takes with "Backup now" while the server keeps running, kept in the backups folder of the data directory. It does not include the keys folder that decrypts stored API keys.
_Avoid_: Snapshot, dump, export (an export is one adventure's story or data)

## German words

The words the German UI and the export's own lines use for these things, one per thing. `GermanWordingTests` reads the last column of this table, which holds only words and commas: a word there is found inside other words too ("Hauptfigur"), two words together only as they stand. What only looks like one of them ("Konfiguration", "Fraktion") and the texts that mean something else by one are named in the test. The DM's prompt templates have words of their own.

| Thing | German | Given up |
| --- | --- | --- |
| DM | DM; "Dungeon Master (DM)" where the app introduces it | Spielleiter |
| Character | Charakter; "Spielercharakter" only beside an NPC | Figur |
| NPC | "Nichtspielercharakter (NSC)" in a sentence that explains; NSC on badges, in lists and on buttons | |
| Player | Spieler; "Mitspieler" for the others in the group | Spielerin, Spielende |
| Max players | maximale Spielerzahl, short "Max. Spieler" | Höchstzahl |
| User | Benutzer | Nutzer |
| Group | Gruppe; "Runde" is only a round | Spielrunde |
| Faction | Fraktion, never "Gruppe" | |
| Action | Handlung | Aktion |
| Condensed action | kürzere Fassung, kürzen | verdicht |
| Down | kampfunfähig | zu Boden |
| Written out | aus der Geschichte geschrieben | ausgeschrieben, ausschreib, auszuschreib |
| Final | endgültig | final |
| Mechanics | Spielmechanik; "mechanische Tags" for the tags | Mechanik |
| Lines, veils | "Kommt nie vor (Lines)", "Nur abseits der Szene (Veils)"; "Grenzen" for both together | Schleier |
| Join request | Beitrittsanfrage, den Beitritt anfragen | um Beitritt, um den Beitritt |
| Provider | Anbieter | Provider |
| Token cap | Token-Grenze | Token-Limit, Tokenlimit |
