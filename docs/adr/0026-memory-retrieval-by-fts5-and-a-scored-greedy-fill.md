# Memories are retrieved by two FTS5 indexes per adventure, scored by fixed weights, and filled greedily without what the prompt already shows

ADR-0011 decided that retrieval works without embeddings: SQLite FTS5 with diacritics folding, prefix indexes, and a trigram table for German compounds. Spec §6 decided that memories are scored by recency + importance + relevance + "shares an entity with the current scene" and greedily filled into their budget. #19 (ADR-0025) left section 10 of the DM's prompt as the empty `IMemoryRetrieval` hook with an 8% cap, and #20 fills it.

The index's storage, two FTS5 tables per adventure that the server creates and keeps in step outside the numbered migrations, is its own decision: [ADR-0028](0028-memory-index-tables-per-adventure-created-by-the-server.md). This ADR is about how retrieval queries, scores and fills.

## The index, in short

Each adventure has a words table (`unicode61 remove_diacritics 2`, prefix indexes of 3 to 6 characters) and a trigram table (`trigram remove_diacritics 1`, for parts of compounds: "Höhle" in "Drachenhöhle").
- Both are keyed by the memory's id.
- Both store the text as `StoryNames.Normalize` makes it: composed, without format characters. `string.Normalize` does nothing under invariant globalization (ADR-0009).
- Both are brought up to the adventure's memories before every retrieval.
- An adventure's search costs, and ranks by, its own memories only, whatever else the server holds. So a regeneration from the same adventure state sends the same prompt.

Why per adventure, how the tables are named, kept, dropped and backed up, and the measurements against one shared index: ADR-0028.

## The query: each source, round-robin, and player text never becomes FTS5 syntax

The sources are:
- each of this round's actions as the DM reads them (an action's condensed version when it has one, ADR-0016);
- the newest DM turn;
- the current scene's summaries (the rounds since the last `scene_ended`).

Each source is normalized as above and read up to 8,000 code points. It is split into words: runs of letters, digits and combining marks.

A word is a term when:
- it has 3 to 40 code points;
- it is not a stop word of running text in the adventure language (`MemorySearch`'s own lists of function words, about 200 per language; #18's list for card names keeps words such as "Old" or "Mann" that may name a thing);
- it is not a word of a player character's name. Those are in every round and most memories. A character named "Wolf" makes "wolf" unsearchable, which is accepted.

Each source's terms are ranked longest first, since longer words are rarer and say more. The query then takes them round-robin: the first of each source, then the second of each, each term once ignoring case, at most 16. A long first action can no longer take every slot from the other players, the DM turn and the scene.

Each term is searched by a crude stem: a word of 7 or more code points loses its last two, one of 5 or 6 its last one. The stem goes in two ways:
- in the words table as a word prefix (`"drache"*` finds "Drachen", `"schwert"*` "Schwertes");
- for stems of 4 or more (the first 8), in the trigram table as a substring.

Scripts written without spaces (Chinese, Japanese) make one "word" per run and are not searchable; they are outside v1's languages.

Safety:
- Every stem goes in as a string in double quotes, with any double quote doubled, and a term holds word characters only. So no operator, column filter, `-`, `^`, `*` or parenthesis of the text means anything to FTS5. The only operators are the `OR`s and stars put there by the server, and the query is a bound parameter.
- Should FTS5 still refuse a query, or the index's catch-up fail (ADR-0028), the search counts as having found nothing (or searches the index as it stands) and its SQLite code is logged, never the text. Retrieval never fails a turn.

## Scoring by fixed weights, each part in [0, 1]

The scoring follows Generative Agents (docs/research/dm-memory.md §2, §3), with entity overlap added:

`score = 0.5 · 0.5^(age / 20) + 1.0 · importance / 10 + 1.5 · relevance + 1.0 · shares`

- **age:** the rounds since the memory's round, at the round being written. Recency halves every 20 rounds.
- **relevance:** each search's negated `bm25()` against the best match of the same search among the memories the prompt may show.
  - The round summaries the prompt shows anyway are left out before ranking, since the newest one usually matches the newest DM turn word for word.
  - The best match is measured against a floor of 1.0. That is about one word found in a quarter of the adventure's memories, and FTS5 counts a word found in half of them as nearly nothing. So a lone weak match does not count as a full one.
  - In a young adventure of a few dozen memories, BM25 scores are small, since every word is in a large share of them. The floor damps relevance there, and importance and recency count for more until the adventure has memories to tell apart. This is accepted: a young adventure's memories are mostly in the prompt anyway (verbatim, compacted, the scene).
  - A match in the trigram table only counts half (`TrigramShare`).
  - A memory found by both searches counts its better match, never both.
- **shares:** the memory's entity names (`memory_entities`, as the Archivist wrote them) include either a card that the turn's text brings in by its alias trigger (#18's automaton over the same text), linked by `EntityCards.ByName`, or a name no card answers to that the text mentions as a whole word. A player character's name never counts, nor a single common word.

How the weights trade off:
- Relevance weighs most: a full match outranks any difference in importance or age alone.
- Sharing an entity outranks nine points of importance.
- Recency weighs half of importance, because the newest rounds are already in the prompt (verbatim, compacted, in the scene). Measured at 1.0, a fact of importance 10 from 50 rounds back, with no match, lost to every fact of importance 3 from the last ten rounds and never came in. At 0.5 it outranks recent trivial facts, while a fact of importance 6 from the round before still outranks it.

The weights are named constants in `MemoryScoring`, and tests pin their effect. Ties go to the lower memory id.

## Close matches of the actions come first, within a third of the section's cap (#69)

The score is a sum, and in a long adventure the sum loses what a player asks about. Measured on the first memory harness run against a real model (English, 40 rounds, 244 memories before round 41, 16k context, room for some 32 memories), asked "What is the smugglers' password?":

| Memory | Rank | Score | Recency | Importance | Relevance | Shares |
|---|---|---|---|---|---|---|
| "The smugglers' password is …" (round 5) | 111 | 2.02 | 0.14 | 0.7 | 1.18 | 0 |
| "The Lantern … pulses faintly, acknowledging the players' renewed determination." (round 31) | 1 | 3.75 | 0.35 | 0.9 | 1.50 | 1 |

- **Sharing an entity stops telling memories apart.** A story of a few entities has nearly every one of them in the scene: 170 of the 244 memories got the 1.0. A fact about a player character, or about someone the turn does not name, gets none. This cost most: without it, the facts missed in that run and in its German twin would have ranked 2nd to 16th.
- **The question's words are few among the turn's.** 14 of the 16 terms came from the narration and the scene, the longest first: "acknowledgment", "acknowledging", "acknowledged" and "acknowledge" took four of them. So the best match, which relevance is measured against, was the fact that repeats the narration.
- Recency and importance added to the gap, but alone would not have hidden the facts.

No fixed weights fix this for good: the crowd grows with the story, and what a memory gets for the scene says nothing about what the player asks. Matched against the question alone, however, each missed fact was the first or second match, whatever the adventure's length.

So each of this round's actions is also searched for by itself, with up to 64 terms (`MaxActionTerms`; a long action keeps the few words that matter). A memory is a **close match** when its relevance to that action, measured against that action's own best match (or the floor of 1.0), is at least 0.5 (`CloseMatch`). An action has at most three, its best ones (`MostCloseMatches`). The close matches go ahead of the score's order: each action's best first, then each action's second, and so on, while their lines fit a third of the section's cap (`CloseMatchShare`). The score's order follows, unchanged.

- **It holds for every turn**, since it reads the actions. The harness's probe counts its question as an action.
- **At most three per action.** With one common word to search for ("I wait."), every memory with that word matches about equally well, often a block of near-copies. The facts the score had lost in the two runs were each the first or second match of their question. The limit has a price: a question of several common words can have its answer further down. Of the 50 probes, one at 12k ("Wie heißt die Einsiedlerin in den Dünen, und was hat Mira ihr für den Weg gegeben?") has its fact in the prompt with five per action and not with three; the names are then still in other lines and in a chapter's summary.
- **Parts of words count only for an action none of whose words any memory has.** Only memories the turn may be offered count here, not the round summaries the prompt shows anyway: the current scene mostly names what the players act on. "Sword" is inside "password", and "trip" inside "strip". So the trigram table is searched only when the words table found nothing; its best match then counts, and "Ich gehe zur Höhle" finds the "Drachenhöhle". What this does not stop, and what it costs:
  - An action with no other matching word still brings in the accident: "I draw my sword" the password, when no memory has a word that starts with "draw" or "swor".
  - Terms are word beginnings, so a word can match another one: "Hand" finds "Handel". The commonest verbs of German actions ("gehe", "komme", "mache", "sehe") are stop words for that reason: "gehe" found "geheim".
  - One word that a memory has, however little it says, and the compound's part no longer makes a close match ("Ich gehe im Nebel zur Höhle"). A long action nearly always has such a word. The part still counts in the score, as before.
- **The limit is a third of the cap, not of what the section gets.** At 16k the section mostly gets its cap, and then at least two thirds of it stay with the score. In a small context it often gets less, as the compacted rounds come first, and the close matches can fill it. That is meant: with room for one to three lines, what a player asks about is the better use of it.
- **The constants bound the exception; they are not tuned.** Thresholds of 0.35 and 0.7, shares of a quarter and a half, and two or five matches per action left the same number of probes with their memory in the prompt at 16k and at 8k.

Measured by replaying the 50 probes and 58 DM turns of the two harness runs (recorded at 16k; replayed at 12k and 8k with the same memories):

| | 16k | 12k | 8k |
|---|---|---|---|
| Probes with a memory that holds the answer in the prompt, before → with close matches | 36 → 45 | 25 → 41 | 9 → 14 |
| DM turns with a memories section at all | 58 | 56 | 20 |
| Close matches' part of the section in those turns, median and most | 14%, 29% | 19%, all | 31%, all |
| Those turns where it is more than a third / more than half / all | 0 / 0 / 0 | 4 / 1 / 1 | 9 / 5 / 4 |
| Memories in the DM turns that gave way | 92 of 1,736 | 101 of 1,203 | 32 of 215 |
| Memories in turns and probes that gave way from the upper half of the score's order | none | 2 | 6 |

It matches words. An action that asks in other words than the memory's ("who is the woman I look for?") finds nothing this way; the embeddings' similarity (ADR-0029) stays part of the score only. A common word can still bring in three weak matches for each action, up to the third. And with many actions in a small context, not even each action's best match fits.

**The seam for #24.** `ISemanticRelevance` gives a memory's cosine similarity with the turn's text. This ADR planned to take the larger of it and the full-text relevance (research §3's `max(norm BM25, cosine)`). #24 instead adds it with a weight of its own, relative to the candidates' mean and best cosine, and only for memories with a vector: [ADR-0029](0029-optional-embeddings-add-a-weighted-cosine-from-vectors-made-in-the-background.md). Without vectors, nothing changes.

## Greedy fill without duplicates, and a system message that does not move with it

The retrieval offers the adventure's memories from earlier rounds, DM-only ones included. They are for the DM's prompt only, and nothing new reaches players (the Codex is #22). It offers them in the order above, the close matches and then the others by their score: as many as the section could hold if every memory were a 40-code-point line (`LimitFor`), at least 50 and at most 2,000. The section's cap is 8% of the budget, about 1,500 code points at 8k and 33,000 at 128k. The round summaries of the rounds from where the turns before left the compaction are not offered (`ShownFrom`).

Section 10 is filled in two steps:
1. Before the older rounds get their room, it gets its room: since #21 ([ADR-0027](0027-chapters-close-in-a-turn-final-hook-after-the-archivist-and-the-prompt-shows-them-in-the-compacted-rounds.md)) what the compacted rounds' section leaves of the rest at the section's whole cap, up to its own cap, whatever the retrieval offers (it measured what the memories take until then).
2. Once the rest of the prompt is known, it fills that room from the same memories, now also without the summaries the scene block actually renders.

So exactly what is rendered elsewhere (compacted, in the scene, or of a round shown verbatim) is left out, and a scene longer than its cap leaves its older rounds to section 10. That rule, "leave out exactly what is rendered", carries over to #21's chapters. Facts always stay in: they hold what a round's text does not say, the secrets among them.

The bible and the sheets beyond their caps count section 10 at its whole room. Their cut, in the system message, never moves with what the retrieval offers. Since #21 the compaction counts that room too: what the retrieval offers changes neither the compacted rounds nor where the window starts (#21's review measured the window moving half as often again at de 16k, and the compacted section crowded out below 12k, when it counted what section 10 took).

In the one turn whose compaction drops the oldest summaries, those are neither shown nor retrieved; from the next turn on they are retrieved.

## Speed

The flow:
1. The index is brought up to date (nothing to do on most turns).
2. One read collects the candidates (id, round, kind, importance, visibility) and their entity names.
3. The two searches, and one more for each action (#69; a second one after it when no memory has any of the action's words), run on connections of their own at the same time. Microsoft.Data.Sqlite's async calls run synchronously, so they go to the thread pool.
4. The texts of the best are read.

The searches join `memories` by `CROSS JOIN`, so FTS5 stays the outer loop. SQLite otherwise reads the adventure's memories by their index and runs the search once per memory (measured: 13 s instead of 17 ms). `bm25()` costs most, so the turn's terms are capped at 16 words and 8 substrings. At 32 and 32 it took 68 ms, and searching one after the other took 28 to 34 ms.

Measured by `MemoryRetrievalSpeedTests`, run alone after the parallel tests, on 5,000 memories of 12 to 40 words, with two actions and a DM turn of some 2,500 characters, debug build on a desktop:
- Zipf-distributed vocabulary of 2,000 words: about 30 ms (some 20 ms without the two actions' own searches, #69).
- The worst case, a vocabulary of 50 story words so every memory matches nearly every term: about 30 ms.
- Six actions: 32 to 39 ms.
- Ten times the server's memories, nine more adventures as large: the same.
- Two actions of 64 long terms each, which no memory has as a word and nearly every one as a part: about 90 ms. Constructed; a real action that long has some word a memory has.

The test fails above 150 ms, when ten times the server's memories cost more than about twice as much, and when the two actions' own searches make it more than about three times as slow (they make it 1.1 to 1.8 times as slow, also on one or two processors). It runs everywhere, CI included. The absolute bound has generous headroom for slow shared runners (one took 51 ms against an earlier bound of 40 ms), so it only catches an order-of-magnitude regression. The relative bounds pin the scaling and the cost of the actions. They compare the fastest of each side's 15 runs, which a runner busy with something else for a while rarely slows, where the median of one side alone could be.

## Considered options

- **A lower weight for sharing an entity instead of close matches (#69).** Simpler, and it does well on the two runs: at 0.25, 43 of 50 probes have their memory at 16k (45 with close matches) and 12 at 8k (14). But it replaces more of what the prompt showed (327 memories of 3,355 against 146), and it still loses facts an action only refers to among other words, in three of the four such cases of `LongAdventureRetrievalTests` and one of its two long actions. The crowd stays; it only weighs less.
- **Other weights instead of close matches (#69).** Weighing shares by how few memories share would have brought all the missed facts back in that run, but at ranks that grow with the adventure. A relevance weight above the sum of the others would let every memory with a word of an action outrank everything, without a bound.
- **Only the actions' words in the query (#69).** Then the DM's turn and the scene find nothing, and the facts still lose the 1.0 for sharing.
- **One shared index, or one with an adventure token in the query.** Rejected in [ADR-0028](0028-memory-index-tables-per-adventure-created-by-the-server.md).
- **Normalizing the text into `memories` itself.** That would change what admins see and what the Archivist wrote (whitespace), for the index's sake.
- **The trigram table only.** It finds prefixes and compound parts alike, but ADR-0011 asks for words with prefix indexes, and word BM25 ranks whole-word matches better than trigram counts do.
- **Our own IDF over per-term queries without `bm25()`.** Faster, but it drops term frequency and BM25, which spec §6 names.
- **Section 10 claiming its whole cap before the compacted rounds.** It starved the older rounds at 8k when the retrieval offered little: compaction every turn. Since #21 it claims its cap only from what the compacted section leaves at its cap, which keeps the section (and its chapters) and makes the window independent of the offer.
- **Rendering chronologically after selecting.** Reads like a story, but the block would no longer say which memory matters most. The retrieval's order it is, as for the cards.
- **Excluding facts of the rounds shown verbatim.** They say what the narration does not (the secrets), so they stay.
- **Ranking terms by their document frequency (`fts5vocab`).** A query more per turn. Length is a good enough proxy for rarity at 16 terms.
