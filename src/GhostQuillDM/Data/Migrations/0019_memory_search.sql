-- Memory retrieval (#20, spec §6 Layers 4, ADR-0011, ADR-0026): every memory (round summaries and facts) is indexed for full-text search, so the
-- DM turn's prompt can retrieve the memories its round is about. Each adventure has two FTS5 tables of its own, created and filled by the server
-- (MemoryIndex) over the memories' text as story names are normalized: memory_words_<id> (words, case and diacritics folded, prefix indexes)
-- and memory_trigrams_<id> (substrings, for German compounds). Per adventure, so a search costs what the adventure's memories cost, whatever
-- else the server holds, and an adventure's ranking depends on its own memories only.
--
-- What keeps an index in step is this version, which triggers bump on every memory added or dropped by any path (an Archivist pass, a rebuild
-- dropping its rounds by cascade), and its count of drops; not while the adventure itself is being deleted, whose tables the server drops with
-- it. The server brings an adventure's tables up to its version before every retrieval, and records in memory_indexes the version and drops it
-- reached and the newest memory id it indexed: while no memory was dropped since, catching up only adds the memories after that id (memory ids
-- only grow). A memory is never edited (memories_verbatim), only added or dropped. ADR-0028.
CREATE TABLE memory_versions (
    adventure_id INTEGER PRIMARY KEY REFERENCES adventures(id) ON DELETE CASCADE,
    version      INTEGER NOT NULL,
    deletions    INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE memory_indexes (
    adventure_id INTEGER PRIMARY KEY REFERENCES adventures(id) ON DELETE CASCADE,
    version      INTEGER NOT NULL,
    deletions    INTEGER NOT NULL,
    max_id       INTEGER NOT NULL
);

CREATE TRIGGER memories_version_insert AFTER INSERT ON memories
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = NEW.adventure_id)
BEGIN
    INSERT INTO memory_versions (adventure_id, version) VALUES (NEW.adventure_id, 1)
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER memories_version_delete AFTER DELETE ON memories
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = OLD.adventure_id)
BEGIN
    INSERT INTO memory_versions (adventure_id, version, deletions) VALUES (OLD.adventure_id, 1, 1)
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1, deletions = deletions + 1;
END;

-- The memories the Archivist wrote before #20: their adventures get a version, so their first retrieval indexes them.
INSERT INTO memory_versions (adventure_id, version) SELECT adventure_id, COUNT(*) FROM memories GROUP BY adventure_id;
