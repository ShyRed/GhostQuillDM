-- Memory retrieval (#20, spec §6 Layers 4, ADR-0011, ADR-0026): every memory (round summaries and facts) is indexed for full-text search, so the
-- DM turn's prompt can retrieve the memories its round is about. Two FTS5 tables over the same text, keyed by the memory's id (their rowid):
--   memories_fts:     words, case and diacritics folded ("nordlich" finds "nördlich", "JÖRG" finds "Jörg"), with prefix indexes for the
--                     prefix queries that catch inflected forms ("Drache*" finds "Drachen");
--   memories_trigram: substrings of three characters and more, folded the same way, for German compounds ("Höhle" finds "Drachenhöhle").
-- The text indexed is the memory's text as story names are normalized (story_normalize, StoryNames.Normalize: composed, no format characters,
-- single spaces), a function the server registers on every connection (Db); queries are normalized the same way. Triggers keep both tables
-- in step with memories, so every path that adds or drops one (the Archivist's pass, a rebuild dropping its rounds, deleting an adventure; all
-- cascades) keeps the index: a memory is never edited (memories_verbatim), only added or dropped. Only the server adds memories (an insert
-- outside it fails for want of the function); a delete needs no function.

CREATE VIRTUAL TABLE memories_fts USING fts5(text, tokenize = 'unicode61 remove_diacritics 2', prefix = '3 4 5 6');

CREATE VIRTUAL TABLE memories_trigram USING fts5(text, tokenize = 'trigram remove_diacritics 1');

CREATE TRIGGER memories_indexed AFTER INSERT ON memories
BEGIN
    INSERT INTO memories_fts (rowid, text) VALUES (NEW.id, story_normalize(NEW.text));
    INSERT INTO memories_trigram (rowid, text) VALUES (NEW.id, story_normalize(NEW.text));
END;

CREATE TRIGGER memories_unindexed AFTER DELETE ON memories
BEGIN
    DELETE FROM memories_fts WHERE rowid = OLD.id;
    DELETE FROM memories_trigram WHERE rowid = OLD.id;
END;

-- The memories the Archivist wrote before #20.
INSERT INTO memories_fts (rowid, text) SELECT id, story_normalize(text) FROM memories ORDER BY id;
INSERT INTO memories_trigram (rowid, text) SELECT id, story_normalize(text) FROM memories ORDER BY id;
