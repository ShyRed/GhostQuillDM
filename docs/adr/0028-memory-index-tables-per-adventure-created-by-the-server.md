# The memory index is two FTS5 tables per adventure, created and kept in step by the server outside the numbered migrations

ADR-0006 decided that the schema comes from numbered SQL migrations, and ADR-0011 assumed one full-text index for retrieval. #20 (ADR-0026) needed both an index whose search cost does not grow with the whole server and BM25 statistics of the adventure's own. These two tables are the only schema the server creates at run time, outside the migrations. That is hard to reverse: every adventure's index lives in tables of its own, and backups carry them.

## Why not one shared index

#20's first version had one pair of tables for all adventures (`memories_fts`, `memories_trigram`). Its review measured the whole retrieval of one adventure:

| Server | Median |
|---|---|
| 1 adventure of 5,000 memories | 21 ms |
| 10 × 5,000 | 135 ms |
| 50 × 5,000 | about 500 ms |

The cost was linear in the server's memories, for three reasons:
- `bm25()` computes its document frequencies by reading each query phrase's whole doclist.
- A prefix query merges every matching term's doclist.
- The join and `bm25()` were evaluated for every match on the server.

The ranking was also server-wide: another adventure writing about wolves changed how "wolf" ranked in this one, so a regeneration was not byte-identical once another adventure had moved on.

An indexed adventure token ANDed into the query (`adv : "a1" AND (...)`) bounds only the per-row work. Measured in Python's SQLite at 50 × 5,000, it took 46 ms (words) + 107 ms (trigram), still far over the ~60 ms aimed at. The trigram table cannot be scoped by a token at all, since its tokens are character triples of the text. Tables per adventure measure 18.6, 18.2 and 17.7 ms at 1, 10 and 50 × 5,000, and rank by the adventure's own memories.

## Names

`memory_words_<id>` and `memory_trigrams_<id>`, where `<id>` is the adventure's integer id (`MemoryIndex.WordsTable` / `TrigramsTable`, formatted invariant from a `long`). No text ever goes into a table name or the SQL built around it.

The startup sweep reads names back from `sqlite_master`. It accepts only virtual tables named with one of the two prefixes, and a suffix that parses as a non-negative integer (`NumberStyles.None`). It then rebuilds the name from that number before dropping, so a name it did not make is never used in SQL. FTS5's shadow tables (`_data`, `_idx`, `_content`, `_docsize`, `_config`) go with their virtual table.

## Lifecycle

**Creation.** Tables are created on demand by `MemoryIndex.Create`, inside the write transaction that first brings the adventure's index up to date. Nothing is created for an adventure that does not exist. The tokenizers are constants in `MemoryIndex`: `unicode61 remove_diacritics 2` with `prefix = '3 4 5 6'`, and `trigram remove_diacritics 1`.

**In step.** Migration 0019 adds `memory_versions` (per adventure, bumped by triggers on every insert into and delete from `memories`, by any path, cascades included) and `memory_indexes` (the version the tables were last brought up to).

Before every retrieval, `MemoryIndex.SyncAsync` brings the tables up to date when the versions differ or a table is missing. It creates any missing table, drops the rows of memories that are gone, adds missing ones normalized in C# (`StoryNames.Normalize`), and records the version, all in one write transaction. A rebuild does the same in its own transaction, so dropped memories leave the index at once. Memories are never updated (ADR-0021).

The migration only gives existing adventures a version. Their first retrieval indexes them: about 0.5 s per 5,000 memories, once.

**Deletion and the sweep.** `MemoryIndex.DropOrphansAsync` drops the tables of every adventure that no longer exists. It runs:
- in the transaction that deletes an adventure (by its host or an admin);
- in the one that deletes a user, whose adventures go with the account;
- at startup, for anything a crash left behind.

## Backups, export and migrations

- **Backups.** "Backup now" (SQLite's online backup API), `VACUUM INTO` and a file copy all carry the index tables like any other: a restored backup has its index. A text dump does not restore FTS5 tables reliably, so restores copy the file (spec §11). If a restore lacks the tables, the next retrieval rebuilds them from `memories`, because sync checks that the tables exist, not only the version. The index is derived, and adds about five times the memories' size to every backup: about 12 MB at 5,000 memories of some 300 characters (words index 2 MB, trigram index 4.4 MB, and the tables' own copies of the text). Contentless tables would save the copies, but lose FTS5's `integrity-check` against content and the text to read by hand.
- **Export.** The per-adventure JSON export (#26) must not include the index tables. They are derived from `memories`, which the export holds. An import rebuilds them at its first retrieval.
- **Migrations.** The Migrator's numbering check concerns the embedded scripts only, and these tables are not migrations. A future migration that changes the index's shape changes `MemoryIndex`'s tokenizers and drops the old tables, or resets `memory_indexes`, so that sync builds them anew. It must never list per-adventure tables by hand.

## Considered options

- **One shared pair of tables, kept by triggers calling a `story_normalize` SQL function the server registers.** This was #20's first version, rejected for its cost and its server-wide statistics. It also failed inserts from any client without the function.
- **An adventure token ANDed into the query.** Not fast enough, and no help for the trigram table (above).
- **Explicit store code instead of a version.** Memories are dropped by cascades (a rebuild drops archived rounds, deleting an adventure drops everything) that no store code sees. The version, bumped by triggers, sees them all.
- **A separate database file per adventure (attached).** Would bound the cost too, but backups, restores and the one-file deployment (ADR-0005) would need to know about many files.
