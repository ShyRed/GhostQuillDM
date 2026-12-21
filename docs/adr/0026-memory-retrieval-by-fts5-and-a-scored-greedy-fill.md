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

**The seam for #24.** `ISemanticRelevance` gives a memory's cosine similarity with the turn's text. This ADR planned to take the larger of it and the full-text relevance (research §3's `max(norm BM25, cosine)`). #24 instead adds it with a weight of its own, relative to the candidates' mean and best cosine, and only for memories with a vector: [ADR-0029](0029-optional-embeddings-add-a-weighted-cosine-from-vectors-made-in-the-background.md). Without vectors, nothing changes.

## Greedy fill without duplicates, and a system message that does not move with it

The retrieval offers the adventure's memories from earlier rounds, DM-only ones included. They are for the DM's prompt only, and nothing new reaches players (the Codex is #22). It offers them best first: as many as the section could hold if every memory were a 40-code-point line (`LimitFor`), at least 50 and at most 2,000. The section's cap is 8% of the budget, about 1,500 code points at 8k and 33,000 at 128k. The round summaries of the rounds from where the turns before left the compaction are not offered (`ShownFrom`).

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
3. The two searches run on connections of their own at the same time. Microsoft.Data.Sqlite's async calls run synchronously, so they go to the thread pool.
4. The texts of the best are read.

The searches join `memories` by `CROSS JOIN`, so FTS5 stays the outer loop. SQLite otherwise reads the adventure's memories by their index and runs the search once per memory (measured: 13 s instead of 17 ms). `bm25()` costs most, so the terms are capped at 16 words and 8 substrings. At 32 and 32 it took 68 ms, and searching one after the other took 28 to 34 ms.

Measured by `MemoryRetrievalSpeedTests`, run alone after the parallel tests, on 5,000 memories of 12 to 40 words, with two actions and a DM turn of some 2,500 characters, debug build on a desktop:
- Zipf-distributed vocabulary of 2,000 words: about 16–20 ms.
- The worst case, a vocabulary of 50 story words so every memory matches nearly every term: about 19 ms.
- Ten times the server's memories, nine more adventures as large: the same, 16–19 ms.

The test fails above 150 ms, and when ten times the server's memories cost more than about twice as much. It runs everywhere, CI included. The absolute bound has generous headroom for slow shared runners (one took 51 ms against an earlier bound of 40 ms), so it only catches an order-of-magnitude regression. The relative bound pins the scaling. It compares the fastest of each side's 15 runs, which a runner busy with something else for a while rarely slows, where the median of one side alone could be.

## Considered options

- **One shared index, or one with an adventure token in the query.** Rejected in [ADR-0028](0028-memory-index-tables-per-adventure-created-by-the-server.md).
- **Normalizing the text into `memories` itself.** That would change what admins see and what the Archivist wrote (whitespace), for the index's sake.
- **The trigram table only.** It finds prefixes and compound parts alike, but ADR-0011 asks for words with prefix indexes, and word BM25 ranks whole-word matches better than trigram counts do.
- **Our own IDF over per-term queries without `bm25()`.** Faster, but it drops term frequency and BM25, which spec §6 names.
- **Section 10 claiming its whole cap before the compacted rounds.** It starved the older rounds at 8k when the retrieval offered little: compaction every turn. Since #21 it claims its cap only from what the compacted section leaves at its cap, which keeps the section (and its chapters) and makes the window independent of the offer.
- **Rendering chronologically after selecting.** Reads like a story, but the block would no longer say which memory matters most. Score order it is, as for the cards.
- **Excluding facts of the rounds shown verbatim.** They say what the narration does not (the secrets), so they stay.
- **Ranking terms by their document frequency (`fts5vocab`).** A query more per turn. Length is a good enough proxy for rarity at 16 terms.
