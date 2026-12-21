-- The Archivist's memory (#17, ADR-0002, ADR-0021): when a round's DM turn becomes final, the "archivist" turn-final hook turns the round
-- into a round summary, facts and open-thread changes. All of it is derived from the event log (ADR-0001): every row names the round it
-- came from, so the rows of a round (and of every round after it) can be dropped and rebuilt (MemoryStore.RebuildAsync). Nothing here is
-- the event log; only a rebuild or deleting the adventure removes rows. Times are ISO 8601 in UTC.

-- One row per archived round: the Archivist's job for it has recorded its result. scene_ended is the model's judgement that the round
-- closed a scene, kept for #21's chapters; dropped counts the operations the server refused (their codes are logged, never their text).
CREATE TABLE round_archives (
    round_id     INTEGER PRIMARY KEY REFERENCES rounds(id) ON DELETE CASCADE,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round        INTEGER NOT NULL,
    dm_turn_id   INTEGER NOT NULL REFERENCES dm_turns(id) ON DELETE CASCADE,  -- the final attempt the Archivist read
    scene_ended  INTEGER NOT NULL CHECK (scene_ended IN (0, 1)),
    dropped      INTEGER NOT NULL DEFAULT 0 CHECK (dropped >= 0),
    archived_at  TEXT    NOT NULL
);
CREATE INDEX round_archives_adventure ON round_archives (adventure_id, round);

-- Memories: a round's summary (one per round) or a fact that became true in it. importance 1–10 ranks it for retrieval (#19); visibility
-- 'dm_only' keeps a secret from players (the Codex, #22).
CREATE TABLE memories (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round_id     INTEGER NOT NULL REFERENCES round_archives(round_id) ON DELETE CASCADE,
    round        INTEGER NOT NULL,
    kind         TEXT    NOT NULL CHECK (kind IN ('round_summary', 'fact')),
    text         TEXT    NOT NULL CHECK (text <> ''),
    importance   INTEGER NOT NULL CHECK (importance BETWEEN 1 AND 10),
    visibility   TEXT    NOT NULL CHECK (visibility IN ('public', 'dm_only')),
    created_at   TEXT    NOT NULL
);
CREATE UNIQUE INDEX memories_one_summary ON memories (round_id) WHERE kind = 'round_summary';
CREATE INDEX memories_adventure ON memories (adventure_id, round);

-- The entities a memory concerns, by name as the Archivist wrote them, in its order. Entity cards come with #18, which links these names to
-- cards; until then they are plain strings.
CREATE TABLE memory_entities (
    memory_id INTEGER NOT NULL REFERENCES memories(id) ON DELETE CASCADE,
    position  INTEGER NOT NULL CHECK (position >= 0),
    name      TEXT    NOT NULL CHECK (name <> ''),
    PRIMARY KEY (memory_id, position)
);

-- Open threads: unresolved plot lines. A thread is opened in one round; its title stays. What happened to it since is its history.
CREATE TABLE threads (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round_id     INTEGER NOT NULL REFERENCES round_archives(round_id) ON DELETE CASCADE,  -- the round that opened it
    round        INTEGER NOT NULL,
    title        TEXT    NOT NULL CHECK (title <> ''),
    created_at   TEXT    NOT NULL
);
CREATE INDEX threads_adventure ON threads (adventure_id, round);

-- A thread's history: one entry per change, never updated, so superseded notes stay with their round. A thread's state is its newest
-- entry's status. Dropping a round (a rebuild) drops its entries; dropping the round that opened a thread drops the thread.
CREATE TABLE thread_entries (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    thread_id  INTEGER NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
    round_id   INTEGER NOT NULL REFERENCES round_archives(round_id) ON DELETE CASCADE,
    round      INTEGER NOT NULL,
    change     TEXT    NOT NULL CHECK (change IN ('open', 'update', 'resolve')),
    status     TEXT    NOT NULL CHECK ((change = 'resolve') = (status = 'resolved') AND status IN ('open', 'resolved')),
    note       TEXT    NOT NULL,
    created_at TEXT    NOT NULL
);
CREATE INDEX thread_entries_thread ON thread_entries (thread_id, round, id);

-- Derived rows change only by being rebuilt: dropped with their round and written anew, never edited in place.
CREATE TRIGGER memories_verbatim BEFORE UPDATE ON memories
BEGIN
    SELECT RAISE(ABORT, 'a memory is rebuilt, never edited');
END;

CREATE TRIGGER memory_entities_verbatim BEFORE UPDATE ON memory_entities
BEGIN
    SELECT RAISE(ABORT, 'a memory is rebuilt, never edited');
END;

CREATE TRIGGER threads_verbatim BEFORE UPDATE ON threads
BEGIN
    SELECT RAISE(ABORT, 'a thread keeps its history');
END;

CREATE TRIGGER thread_entries_verbatim BEFORE UPDATE ON thread_entries
BEGIN
    SELECT RAISE(ABORT, 'a thread keeps its history');
END;

CREATE TRIGGER round_archives_verbatim BEFORE UPDATE ON round_archives
BEGIN
    SELECT RAISE(ABORT, 'an archived round is rebuilt, never edited');
END;

-- Only a final round is archived (ADR-0017: only final turns change memory), and only from its final attempt.
CREATE TRIGGER round_archives_of_final_rounds BEFORE INSERT ON round_archives
WHEN NEW.dm_turn_id IS NOT (SELECT final_dm_turn_id FROM rounds WHERE id = NEW.round_id)
BEGIN
    SELECT RAISE(ABORT, 'only a final DM turn is archived');
END;
