# Mechanical tags are fixed tag lines that the server hides while streaming, stores apart from the narration, and applies through the turn-final hook

ADR-0004 decided that game mechanics travel as tag lines at the end of a DM turn and that the server rolls the dice. #13 decides the format, how the tags stay hidden and unforgeable, when they apply, and how dice, death mode and broken tags work.

**One fixed line format, English keywords in every language.** A tag is `[[keyword: Name | argument | …]]` on a line of its own after the narration:
- `[[check: Mira | Agility | 13]]`: Mira's player is asked to roll Agility against 13;
- `[[hp: Mira | -3]]`: damage, or healing with a plus sign;
- `[[condition+: Mira | poisoned]]` and `[[condition-: Mira | poisoned]]`;
- `[[item+: Mira | rope]]` and `[[item-: Mira | rope]]`.

Both template languages teach these lines in their mechanics rules (`dm-system`). The keywords stay English in a German adventure, so one parser serves every language; the names, attributes, conditions and items are written as the adventure writes them. A test checks that both languages teach the same tags and that the examples parse. The format is meant to be easy for 7–8B models: one line per change, a keyword they already know, a separator they rarely use in prose.
- **What counts as a tag**: `[[`, a known keyword (spaces and case around it are forgiven) and a colon. Any other bracketed text is narration, stays visible and triggers nothing: `[[Closed]]`, `[Check: the lock holds] and it does`, `[hp: 3]` inside a sentence.
- **A bracket short**: a line made up only of `[`, a known keyword, a colon and the rest (`[hp: Mira | -3]`) is a tag a small model wrote a bracket short. It is hidden and counts as broken, so it is rewritten (below). While a turn streams, a single `[` is held back only at the start of a line, until the line shows whether anything else follows it; then it was narration after all.
- **Where a tag ends**: at the last bracket of its closing `]]`, so a bracket inside an item ("map [old]") stays in its text. If the line ends first, the tag was cut off.
- **Arguments**: an HP change needs its sign (an unsigned number could mean a new value); a real minus sign (−) or an en dash (–) counts as one. A difficulty is a whole number from 1 to 40. A name, attribute, condition or item has at most 60 characters.

**Tags never reach players.** Every tag is hidden, whether its arguments parse or not.
- **While a turn streams**: every piece of text passes a `TagFilter` before it becomes live text (`LiveTurn`). The filter holds back a possible tag start (`[`, `[[`, `[[hp: Mi`) until it knows, so a tag split across deltas never shows, not even its first bracket. The snapshot a late browser gets is built from the filtered text.
- **In storage**: the stored attempt keeps the narration without tags (`dm_turns.text`) and the parsed tags as a JSON array (`dm_turns.mechanics`), both set when the attempt settles. Lines that held only tags are dropped; nothing else in the narration changes (trailing spaces, Markdown hard breaks, stay). The `dm_turn` event, replay, the story and later prompts therefore only ever see the narration. The same filter splits a finished turn, so what streamed and what is stored hide the same text.
- **In later prompts**: the DM reads past turns as narration only, plus a compact state block from the character sheets (HP, Down or dead, conditions, inventory) in the instruction, and the round's check requests with the server's rolls.

**Players cannot write tags.** Models echo character names and quote actions, and an echoed tag would apply. So:
- A character name may not hold `[ ] | < > "` (`character_name_reserved`), and is unique in its adventure, ignoring case in any script (`character_name_taken`), checked whenever a name is set or changed; saving a sheet under the name it has never clashes. Names are how tags find characters. Attribute names may not hold `[ ] |` (`attribute_name_reserved`), which would break check tags.
- In every player-written text that goes into a prompt (names, actions, condensed versions, sheet fields, and the action in the condense prompt), `[[` and `]]` become look-alikes (⟦ ⟧), as `<` and `>` already do. OOC chat never reaches a prompt.
- Migration 0011 gives existing names look-alikes for the reserved characters. Duplicates are numbered (" (2)", " (3)", …, never onto a name already taken) at every server start, after the migrations (`CharacterStore.RepairDuplicateNamesAsync`): it compares names as the server does, which SQLite's `lower()` cannot (it folds ASCII only).

**Tags are tied to characters when the attempt is stored.** When an attempt is recorded (or the host's edit stored), each tag's name is resolved to the character with a player of that name at that moment, and the id is stored with the tag. The hook applies by id, and the next round's check requests are tied to the id. A rename between the turn and its finality changes nothing, and while a DM turn or regeneration is being written (the DM wrote from the names its prompt showed) a rename is refused (`dm_turn_running`). A tag that names nobody playing, or, defensively, more than one character, stays without an id and applies to nobody; the host sees such tags in the edit window (`editWindow.unresolved`).

**Broken tags are rewritten by the utility model before the attempt is recorded.** When a reply holds a tag whose arguments do not parse, or ends in the middle of a tag, the attempt's background work (`DmWork`, `TagExtractor`) makes one call to the provider's utility model.
- **The call**: the model gets the broken tag lines, with the narration as context, and returns them in the fixed format, parsed by the same parser. The tags that did parse are kept as they are. The call is an interactive LLM job with the DM's call timeout, because players are waiting for the turn. The narration may echo player text, so it is fenced (`<dm-turn>`, `<broken-tags>`, with angle brackets neutralised) and declared not to be instructions.
- **If that fails**: when the call fails, its reply does not parse, or it finds no tag (`NONE`), the attempt keeps its valid tags and records `mechanics_error = 'mechanics_unreadable'`. The host sees in the edit window that the rest was dropped, and can add it by editing the turn.
- **No narration**: a reply that is nothing but tags fails like an empty reply (and is retried once, ADR-0018).
- We chose extraction before recording over extraction in the hook (`Started`/`CompleteAsync`, ADR-0017): the attempt carries its mechanics from the moment it is stored, the host can see and correct them in the edit window, and the hook stays a plain database hook. The cost is that a turn with broken tags settles a little later (the live text has already streamed; only its final event waits).

**The host's edit can carry tags too.** The editor shows the turn's narration followed by its tag lines. Only the host gets them, as `editWindow.mechanics` of `GET …/round`; loading a newer version into the editor fetches that version's tags. An edit is split the same way. A broken tag in an edit is refused (`invalid_mechanical_tag`, checked after the host check) instead of extracted: the host is there to fix it, and a command must not make an LLM call.

**Tags apply through the "mechanics" turn-final hook.** `MechanicsHook` is a database hook (ADR-0017): when a round's DM turn becomes final, its job reads the final attempt's tags and applies them to the character sheets in the job's transaction, so they apply exactly once, in round order, across restarts. Regenerating or editing before that applies nothing; only the attempt that becomes final counts. Finishing makes the last turn final, so its mechanics apply too (accepted).
- Only characters with a player change; a tag without one is ignored, and the log records only a count, never names (they are player or provider text).
- HP stays between 0 and max HP. A condition is added once; an item may be gained more than once; removing one that is not there changes nothing.
- One `mechanics_applied` feed event tells everyone what changed, and the browser refreshes the sheets. The event is appended in the job's transaction and published by the dispatcher after the commit (`TurnFinalJob.Publish`). A run that can no longer mark its job is rolled back, its work with it.

**Death mode.** In a *heroic* adventure a character at 0 HP is **Down**: out of action until healed, never dead without the player's consent. Down is derived from HP and never stored; the server never kills a heroic character, and consent is the table's business in the story. In a *deadly* adventure a character at 0 HP is **dead** (`characters.dead`, set by the hook, never cleared), and its HP no longer changes.
- **Out of action**: a Down or dead character cannot act or roll (`character_down`, `character_dead`), and its player sees why; OOC chat stays open. It is recorded as holding back, the round does not wait for it, and the DM reads its state.
- **When the mechanics take effect**: a job that brings a character to 0 HP leaves after-commit work (`TurnFinalJob.AfterCommit`), which the dispatcher runs at the end of the pass, after every job due in it (so a backlog applies all its rounds first): it starts the round's DM turn if every character that can still act has acted. This happens on whichever pass the job succeeds, a retry's or a restart's too.
- **If nobody can act**: if every character is out of action, nobody acts, and the host starts the turn (the DM can heal or rescue).
- *Since #14 (ADR-0022)*: the server still never kills a heroic character by itself, but a Down character's player may let it die (confirmed), which sets `characters.dead` as in a deadly adventure and tells the DM's next turn. A dead character's player may build a new character; the dead one is then written out.

**The server rolls the dice.** A check tag of a round's current turn (its newest done attempt) is a **check request** for the next round if its character has a player and an attribute of that name on its sheet. Its player gets a Roll in the action box (`myChecks` of `GET …/round`) and presses it: `POST /api/adventures/{id}/roll` with the round and the check request's id. The id is the asking attempt and the check's place among its check tags, so a request the host has since regenerated or edited away is never rolled for (`no_check`).
- **The roll**: d20 + the attribute's value against the difficulty, a success when the total reaches it, no critical rules. The die comes from `IDice`, a seam tests replace; the server's `CryptoDice` uses `RandomNumberGenerator.GetInt32`.
- **Storage**: one roll per check request (`rolls`, unique per round and check, verbatim, never deleted while the adventure exists, refused once the round's DM turn has started; since #14, ADR-0022, a departed player's roll in a round whose DM turn has not started is deleted unrevealed).
- **Who sees it**: its player at once; everyone else when the DM turn starts, with the actions (`checks` of `dm_turn_started`). The DM reads it in that round's instruction.
- **Not rolled**: a check its player did not roll by then stays unrolled, and the DM is told so (a Down or dead character's, that it could not roll). The DM never rolls for players.
- **A roll closes the edit window**, like the round's first action: it is the start of the character's part of the round, and a check request must not change after someone rolled for it. A trigger makes sure a roll answers the final turn before its round, and a roll is refused while that turn is regenerated (`dm_turn_regenerating`).

We chose:
- server-side hiding over hiding in the browser, so tags are never sent to players at all;
- a structured column over keeping the raw reply, so nothing else has to strip tags again;
- rolls in their own table over columns on `actions`, because a player may roll before writing the action.

## Consequences

- Migration 0011 adds `dm_turns.mechanics` and `mechanics_error`, `characters.dead` and `rolls`, and renames characters whose names break the new rules. Turns written before #13 have no mechanics.
- The raw reply with its tags is not kept in the event log; the call log (#16) keeps what the model returned. The tags themselves are kept, structured and tied to characters, with the attempt.
- A turn with broken tags costs one more LLM call, and its final event waits for it.
- A player who submits an action without rolling may start the DM turn (being the last to act) with the check unrolled; the action box asks them to roll first.
- Dead characters still appear in prompts (marked dead) and still get holding-back rows; Down and dead characters no longer count for starting the turn.
- A character whose own action closed the window that brings it to 0 HP keeps that action in the round.
- What defusing brackets cannot stop: a player who asks the DM in words to write a tag line. Only the DM's instructions stand against that; it is inherent in letting a model write tags.
- A tag in the middle of a sentence leaves a double space in the narration.
- If every character of a heroic party is Down, nobody can act, and the host starts each turn until the DM heals someone.
