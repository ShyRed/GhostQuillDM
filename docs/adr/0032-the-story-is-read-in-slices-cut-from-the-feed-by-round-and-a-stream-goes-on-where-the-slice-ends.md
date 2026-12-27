# The story is read in slices cut from the feed by round, and a stream goes on where the slice ends

Opening an adventure replays its whole feed (ADR-0013). At 100 rounds that was 416 KB and 240 phone screens, at 300 rounds 1.2 MB and 704, and the browser spent seconds on it. The user decided on 2026-12-23 to split playing from reading: a **playing page** that shows the last 3 rounds, and **reading pages**, one per chapter, addressed by a round number. This ADR decides how the server hands out parts of the story. The pages themselves came with #102 and #142; where each reader stopped comes in a later ticket. The endpoints' meaning is hard to reverse once pages and links build on it.

**Two reads beside the stream, which does not change.**
- `GET /api/adventures/{id}/story` answers with a **slice**: the stored feed events of a run of rounds. It takes exactly one of
  - `last=3`: the newest rounds (1 to 10), and with them the newest 50 OOC messages;
  - `before={round}&count=10`: the rounds before one (1 to 10, 10 if not given);
  - `chapterOf={round}`: the chapter that holds the round.
- `GET /api/adventures/{id}/ooc?before={eventId}`: the 50 OOC messages before one, and whether there are `more`.

Every slice has the same shape: `firstRound`, `lastRound`, `newestRound`, `chapters`, `events` (each with its `id`, `type` and `data`, the payload as stored), `through`, and for `last` also `ooc`. So the playing page and the reading pages read it with the same code, and draw a round from the same events the stream sends.

**`through` joins the slice to the stream.** It is the adventure's newest feed event, read in the same read transaction as the slice. A browser opens the stream with `?after={through}` and gets everything that came later: no gap, nothing twice. We chose this over a stream that begins with a slice, which would have mixed two orders in one stream and changed what `Last-Event-ID` means.

**Slices are cut from the feed, never from the event log.** An action nobody else has seen yet is in `actions` but not in `feed_events` (ADR-0015), so a slice cannot show it, whatever is asked and whoever asks, its author included. Reading the rounds and actions tables would have needed that rule again in every query. From elsewhere come only the chapters' bounds, which are public in the Codex (ADR-0030). A round can be asked for once it is **told**: its DM turn has started (`invalid_round` before that).

**Where a round is in the feed.** Round *n* starts at its first `dm_turn_started` and ends where round *n + 1* starts. Round 0 starts at the beginning of the feed, so it holds what happened in Setup. What happens in a player phase (a join, a Codex edit, who has acted) therefore belongs to the round before it, as on the screen, where it stands below that round. One event is taken by its round number instead: `mechanics_applied` comes once the turn is final, usually after the next round's DM turn has started, and long after when its job was retried (ADR-0017). The OOC chat belongs to no round.

**What a later attempt overtook is left out.** The feed keeps every version of a DM turn (ADR-0017). A slice has, of each round's attempts:
- the newest finished DM turn;
- the first `dm_turn_started`, and the newest one if it reveals something else (after the host's Retry a check may read differently, because its character is down by then);
- a failure, an automatic retry or a regeneration **only while it is where the round stands**: it is the round's newest attempt event and the turn is not final. Without it the playing page would show a failed round as one still being written.

**The events come in the order to show them.** That is the order of their ids, with one exception. A later round keeps its place among the lines around it by its first `dm_turn_started`, but the opening has none: rewritten after somebody joined, it would come below that line, while the screen shows it above. So the opening's newest turn takes the place of its first attempt since the last failed start (a failed start removes the unfinished opening from the screen). The id to go on from is `through`, never the last event's.

Everything else is sent as stored. The rule can be applied again after more events came, with the same result as applying it once to all of them. That is what makes a slice taken in the middle of a failure and the stream after it add up.

**The contents list has no holes.** `chapters` lists the runs of rounds from round 0 to the newest round told, each with `firstRound`, `lastRound` and `closed`. Closed chapters have their Codex number, and the open chapter comes last with the next one. While a rebuild closes chapters again (ADR-0027), the rounds between the ones it kept are a run without a `number`. So every round is in exactly one run, "previous" and "next" always lead somewhere, and a link that names a round keeps working when the numbers shift.

**A long chapter comes in parts.** A closed chapter comes whole up to 100 rounds, the highest chapter fallback. Only one that closed late (after a given-up job, or with rounds from before there were chapters) is longer. An open chapter, or a run without a number, comes 10 rounds at a time, since a stuck job can hold it open without limit. The parts are counted from the chapter's first round and the answer is the part holding the round asked for, so `chapterOf={lastRound + 1}` is the next part, without an overlap. That holds while the chapter stays open. If it closes between two requests, the next answer is the closed chapter, whole or in parts of 100, and brings the earlier rounds again.

**Who reads.** The host and the players; everyone else gets 404, admins who take no part included, as for the stream. The role is read in the slice's own transaction, so nothing committed after a player was kicked reaches them (#14). Numbers out of range are refused (`invalid_request`), not cut to the limit: a page that asks for too much has a bug, and should not take 10 rounds for the 50 it wanted.

**No index.** Measured with 4 actions and 3 OOC messages per round (SQLite, warm cache, median of 15): the last 3 rounds with the OOC chat take under 0.1 ms at 30, 300 and 1,000 rounds, because everything is found from the feed's end (2.5 ms at 1,000 rounds in an adventure without any OOC chat, which is searched to its start). The slowest read, an old chapter at 1,000 rounds, takes about 5 ms. Long actions cost more, because looking for an old round reads the `dm_turn_started` of every later one with all its action texts: 20 to 45 ms at 300 rounds in which each action has 20,000 characters (the default limit), and about 100 ms at 1,000 rounds with 10,000 each. The newest rounds stay under 1 ms then too. These are extremes, and only old rounds are slower. Should it ever matter, an index on the round number of the `dm_turn_started` events avoids reading them. An index on adventure, type and id would save about 2 ms of the 5, which does not pay for a migration and for another write with every event.

## Considered options

- **The feed's events by id range, paged by the browser.** Rejected: the browser would not know where a round starts, and would load OOC chat and superseded versions to throw them away.
- **Rounds as ready-made objects** (actions, turn, rolls). Rejected: a second format for the same story, which the stream's events would have to be merged into, and the event log would have to be read for it.
- **All failed attempts left out.** Rejected: see above, a round that has failed must say so.

## Consequences

- No migration, no change to the stream or to any stored event. The playing page uses the endpoints since #102: `last=3` to open, `before=` for a few earlier rounds, `/ooc?before=` for older messages. The reading pages use `chapterOf=` since #142, and "The story so far" only links to them, so the playing page never holds more than its reader asked for step by step.
- **A reading page is addressed by a round**, `#/adventures/{id}/story/{round}`, and never by a chapter number: links that players send each other must survive a rebuild. It opens no stream and shows the story as it was when it was loaded. When its address names a later round of a long chapter it asks for that round's part first, then for the parts before it, a few side by side, and starts again if the chapter's bounds have changed between two answers. As more parts are loaded its address moves, in place, to the first round that was asked for (when the chapter has closed meanwhile, its answer starts earlier), so a reload and going back load as much again. Where the reader was is kept as a round and its place on the screen, not in pixels: by then the page may start with another round. If that round is on another page, the page opens at the round of its address.
- During a rebuild, and while a stuck job holds a chapter open, all rounds after the last closed chapter are one open chapter, so a link far into it loads every part before its round: round 250 of a run from round 0 takes 26 requests, 5 at a time. We accept that for the time of a rebuild; a page that starts in the middle would need a way to load backwards.
- Both pages draw rounds and lines from the events with the same code (`js/story-rounds.js`). What can still happen to a round (live text, failures, retries, the edit window) is the playing page's alone.
- Rules for the browser:
  - It does not show stream events of rounds older than the oldest one it loaded, but keeps them. When a slice with such a round arrives, it applies the kept events with an id above that slice's `through`; the slice has the others. Without this, mechanics applied while the slice was on its way would be missing until a reload.
  - It draws a slice's `events` in the order they come, and does not sort them by id.
  - When the next part of a chapter arrives, it compares `firstRound` with what it has, and replaces the rounds it already shows (the chapter may have closed in between). If the chapter has closed before that part, the rounds asked for are in the next chapter, and the page gives way to that one's. This is for the reading pages: slices asked for with `before=` never overlap.
  - A failed regeneration that was shown goes away when the turn becomes final (`dm_turn_final`): a slice taken after that no longer has it.
  - It ignores live text of an attempt that the slice already shows as finished or failed, as the story panel does today. A slice can hold an event that is committed but not yet published, whose live text a stream opened right then still announces.
  - After a `reset` it loads the slice again instead of waiting for the full replay.
- The tests run the app's own story panel on the slice and the real stream, with the slice taken at every point of an adventure that has failures, retries, regenerations, edits, late mechanics, joins (one before the opening is rewritten) and a leave, and compare it with the full replay.
