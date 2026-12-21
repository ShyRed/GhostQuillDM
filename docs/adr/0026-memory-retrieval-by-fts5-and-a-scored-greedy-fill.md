# Memories are retrieved by two FTS5 indexes per adventure, scored by fixed weights, and filled greedily without what the prompt already shows

ADR-0011 decided that retrieval works without embeddings: SQLite FTS5 with diacritics folding, prefix indexes, and a trigram table for German compounds. Spec §6 decided that memories are scored by recency + importance + relevance + "shares an entity with the current scene" and greedily filled into their budget. #19 (ADR-0025) left section 10 of the DM's prompt as the empty `IMemoryRetrieval` hook with an 8% cap, and #20 fills it.

These choices are hard to reverse:
- The index lives in the database, as two tables per adventure.
- Migration 0019 adds the version tables and triggers that keep the index in step.

## Two FTS5 tables per adventure, kept in step by a version

Each adventure has two tables of its own:
- `memory_words_<id>` (`unicode61 remove_diacritics 2`, prefix indexes of 3 to 6 characters) finds words, with case and diacritics folded.
- `memory_trigrams_<id>` (`trigram remove_diacritics 1`) finds substrings of three or more characters, so a part of a compound is found ("Höhle" in "Drachenhöhle").

Both are keyed by the memory's id (their rowid). Both store the text as `StoryNames.Normalize` makes it: composed, without format characters, single spaces. `string.Normalize` does nothing under invariant globalization (ADR-0009), so a decomposed "Jo\u0308rg" or a soft hyphen inside a word is indexed as the story's names are compared.

Keeping the tables in step (`MemoryIndex`):
- Triggers on `memories` bump the adventure's `memory_versions` on every insert and delete, by any path. That covers the Archivist's pass and a rebuild, whose memories go by cascade with their archived round.
- The server brings an adventure's tables up to that version before every retrieval and records the version it reached in `memory_indexes`. Bringing them up means:
  - creating the tables if they are missing, as after the migration or a restore without them;
  - dropping the rows of memories that are gone;
  - adding the missing ones, normalized in C#.
- A rebuild does the same in its own transaction, so what it drops leaves the index at once. The rounds it queues are indexed before the next retrieval.
- A memory is never edited (ADR-0021).
- Migration 0019 only gives existing adventures a version, so their first retrieval indexes their memories. Indexing at the first retrieval took about 0.5 s per 5,000 memories in the speed test, and happens once.
- Deleting an adventure drops its tables in the same transaction, and so does deleting a user whose adventures go with the account. Startup drops the tables of any adventure that is gone.

Table names hold the adventure's id only, a number, so no text ever goes into the SQL. No SQL function is registered: the server normalizes before it inserts. So a dump or a foreign client never meets a function it lacks. A restore that lacks the index tables gets them rebuilt by the next DM turn.

**Why per adventure.** First, one table for all adventures made the search cost grow with the whole server, measured as words plus trigram in one worst-case query:

| Server | One shared table | With an adventure token ANDed into the query | Tables per adventure |
|---|---|---|---|
| 1 × 5,000 memories | 21 ms | 16 ms (7.5 + 8.9) | 18.6 ms |
| 10 × 5,000 | 135 ms | 47 ms (16.8 + 30.4) | 18.2 ms |
| 50 × 5,000 | 496 ms | about 150 ms (45.9 + 107.4) | 17.7 ms |

The first column is the whole retrieval of one adventure, measured by #20's review. The second is the two searches alone, in Python's SQLite. The third is the whole retrieval, Release build, same worst-case vocabulary.

- `bm25()` computes its document frequencies by reading each query phrase's whole doclist.
- A prefix query merges every matching term's doclist.
- An indexed adventure token ANDed into the query bounds only the per-row work.
- The trigram table cannot be scoped by a token at all, since its tokens are character triples.
- Only tables of their own make an adventure's search cost what its own memories cost.

Second, BM25's statistics (the number of rows, the document frequencies, the average length) are the adventure's own. Another adventure writing about wolves no longer changes how "wolf" ranks here. So a regeneration from the same adventure state sends the same prompt, whatever else the server does.

The price: two tables per adventure in the schema (with FTS5's shadow tables, about ten schema entries each), which every connection parses once. The schema's other writes already re-prepare statements, so this is accepted at the scale of a self-hosted server.

**Size.** The index is about five times the memories it indexes: about 12 MB at 5,000 memories of some 300 characters (words index 2 MB, trigram index 4.4 MB, and the two tables' own copies of the text). Backups grow by the same. Contentless tables would save the copies, but they lose FTS5's `integrity-check` against content and the text to read by hand.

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
- Should FTS5 still refuse a query, the search counts as having found nothing and its SQLite code is logged, never the text. Retrieval never fails a turn.

## Scoring by fixed weights, each part in [0, 1]

The scoring follows Generative Agents (docs/research/dm-memory.md §2, §3), with entity overlap added:

`score = 0.5 · 0.5^(age / 20) + 1.0 · importance / 10 + 1.5 · relevance + 1.0 · shares`

- **age:** the rounds since the memory's round, at the round being written. Recency halves every 20 rounds.
- **relevance:** each search's negated `bm25()` against the best match of the same search among the memories the prompt may show.
  - The round summaries the prompt shows anyway are left out before ranking, since the newest one usually matches the newest DM turn word for word.
  - The best match is measured against a floor of 1.0. That is about one word found in a quarter of the adventure's memories, and FTS5 counts a word found in half of them as nearly nothing. So a lone weak match does not count as a full one.
  - A match in the trigram table only counts half (`TrigramShare`).
  - A memory found by both searches counts its better match, never both.
- **shares:** the memory's entity names (`memory_entities`, as the Archivist wrote them) include either a card that the turn's text brings in by its alias trigger (#18's automaton over the same text), linked by `EntityCards.ByName`, or a name no card answers to that the text mentions as a whole word. A player character's name never counts, nor a single common word.

How the weights trade off:
- Relevance weighs most: a full match outranks any difference in importance or age alone.
- Sharing an entity outranks nine points of importance.
- Recency weighs half of importance, because the newest rounds are already in the prompt (verbatim, compacted, in the scene). Measured at 1.0, a fact of importance 10 from 50 rounds back, with no match, lost to every fact of importance 3 from the last ten rounds and never came in. At 0.5 it outranks recent trivial facts, while a fact of importance 6 from the round before still outranks it.

The weights are named constants in `MemoryScoring`, and tests pin their effect. Ties go to the lower memory id.

**The seam for #24.** `ISemanticRelevance`, absent until #24, gives a memory's cosine similarity with the turn's text in [0, 1]. Relevance is then the larger of it and the full-text relevance (research §3's `max(norm BM25, cosine)`). Nothing else changes when it comes.

## Greedy fill without duplicates, and a system message that does not move with it

The retrieval offers the adventure's memories from earlier rounds, DM-only ones included. They are for the DM's prompt only, and nothing new reaches players (the Codex is #22). It offers them best first: as many as the section could hold if every memory were a 40-code-point line (`LimitFor`), at least 50 and at most 2,000. The section's cap is 8% of the budget, about 1,500 code points at 8k and 33,000 at 128k. The round summaries of the rounds from where the turns before left the compaction are not offered (`ShownFrom`).

Section 10 is filled in two steps:
1. Before the older rounds get their room, it measures what it takes: the memories whole in score order, skipping one that does not fit, without the round summaries of the rounds from where this turn's compaction starts.
2. Once the rest of the prompt is known, it fills that room from the same memories, now also without the summaries the scene block actually renders.

So exactly what is rendered elsewhere (compacted, in the scene, or of a round shown verbatim) is left out, and a scene longer than its cap leaves its older rounds to section 10. That rule, "leave out exactly what is rendered", carries over to #21's chapters. Facts always stay in: they hold what a round's text does not say, the secrets among them.

The bible and the sheets beyond their caps count section 10 at its whole cap. Their cut, in the system message, never moves with what the retrieval offers. The compaction counts what section 10 actually takes, as it counts the cards.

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

The test fails above 40 and 60 ms, and when ten times the server's memories cost more than about twice as much.

## Considered options

- **One shared table, kept by triggers calling a `story_normalize` function the server registers.** This was #20's first version. Its cost and its BM25 statistics were server-wide: other adventures changed an adventure's ranking, and a regeneration was not byte-identical once another adventure had moved on. Inserts outside the server failed for want of the function.
- **An adventure token ANDed into the query.** It made the 50 × 5,000 search about 150 ms instead of about 500; see the table above.
- **Explicit store code instead of a version.** Memories are dropped by cascades (a rebuild drops archived rounds, deleting an adventure drops everything) that no store code sees. The version, bumped by triggers, sees them all.
- **Normalizing the text into `memories` itself.** That would change what admins see and what the Archivist wrote (whitespace), for the index's sake.
- **The trigram table only.** It finds prefixes and compound parts alike, but ADR-0011 asks for words with prefix indexes, and word BM25 ranks whole-word matches better than trigram counts do.
- **Our own IDF over per-term queries without `bm25()`.** Faster, but it drops term frequency and BM25, which spec §6 names.
- **Section 10 claiming its whole cap for everything after it.** It starved the older rounds at 8k when the retrieval offered little: compaction every turn.
- **Rendering chronologically after selecting.** Reads like a story, but the block would no longer say which memory matters most. Score order it is, as for the cards.
- **Excluding facts of the rounds shown verbatim.** They say what the narration does not (the secrets), so they stay.
- **Ranking terms by their document frequency (`fts5vocab`).** A query more per turn. Length is a good enough proxy for rarity at 16 terms.
