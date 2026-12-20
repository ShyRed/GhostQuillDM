-- Starting an adventure (#8): the campaign bible, and the event log of rounds and DM turns (ADR-0001, ADR-0003, ADR-0014).

-- The campaign bible: the DM's hidden plan, generated from the premise when the adventure starts (docs/spec.md §3).
-- DM-only: the host can read and edit it, players never get it. One per adventure; starting again after a failed bible
-- generates a new one, while a finished bible (with the host's edits) is kept for the next start (ADR-0014).
-- It is not part of the event log: it is generated from the settings, and the host may rewrite it.
CREATE TABLE campaign_bibles (
    adventure_id INTEGER PRIMARY KEY REFERENCES adventures(id) ON DELETE CASCADE,
    generation   INTEGER NOT NULL DEFAULT 1,          -- counts the generations, so a late result can only settle its own
    status       TEXT    NOT NULL CHECK (status IN ('pending', 'done', 'failed')),
    text         TEXT    NOT NULL DEFAULT '',
    error        TEXT,                                -- failed: the error code (e.g. 'http_error', 'interrupted')
    updated_at   TEXT    NOT NULL,
    edited_at    TEXT                                 -- when the host last edited it, if ever
);

-- The event log (ADR-0001): rounds and the attempts at their DM turns, verbatim and never deleted. Deleting the whole
-- adventure removes them with it (ON DELETE CASCADE); nothing else may (triggers below).
-- A round is the players' actions followed by the DM turn that resolves them; round 0 is the opening narration (ADR-0003).
-- Actions (#9) will reference rounds; finality and the edit window (#10) add columns here.
-- AUTOINCREMENT: ids are never reused, so live keys and feed payloads naming a round cannot point at another one later.
CREATE TABLE rounds (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    number       INTEGER NOT NULL CHECK (number >= 0),
    created_at   TEXT    NOT NULL,
    UNIQUE (adventure_id, number)
);

-- Every attempt at a round's DM turn, in order: the first generation, and later retries (#11) and regenerations (#10)
-- each add a row rather than change one, so nothing the DM wrote is ever overwritten. The round's DM turn is its newest
-- attempt with status 'done'. A failed attempt keeps its error code but no text (spec §5: the partial text is discarded).
-- The DM writes these rows, no user does, so no user ids are stored; prompts are not stored here (the call log, M3).
CREATE TABLE dm_turns (
    id                INTEGER PRIMARY KEY AUTOINCREMENT,
    round_id          INTEGER NOT NULL REFERENCES rounds(id) ON DELETE CASCADE,
    attempt           INTEGER NOT NULL CHECK (attempt >= 1),
    status            TEXT    NOT NULL CHECK (status IN ('pending', 'done', 'failed')),
    text              TEXT    NOT NULL DEFAULT '',   -- done: the narration exactly as the model wrote it
    error             TEXT,                          -- failed: the error code
    prompt_tokens     INTEGER,
    completion_tokens INTEGER,
    finish_reason     TEXT,                          -- done: why the model stopped, as it said ('stop', or 'length' when cut off by max_tokens)
    created_at        TEXT    NOT NULL,
    finished_at       TEXT,
    UNIQUE (round_id, attempt)
);

-- Never deleted: only deleting the adventure removes its event log. SQLite deletes the adventure row before it cascades
-- to its children, so the parent is gone exactly when the cascade is under way.
CREATE TRIGGER rounds_never_deleted BEFORE DELETE ON rounds
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = OLD.adventure_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;

CREATE TRIGGER dm_turns_never_deleted BEFORE DELETE ON dm_turns
WHEN EXISTS (SELECT 1 FROM rounds WHERE id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;

-- Verbatim: an attempt changes only while it is pending (to done or failed); after that nothing about it changes. An edit
-- by the host or a regeneration (#10) and a retry (#11) become new attempts. Columns that later tickets add to dm_turns for
-- settled attempts need this trigger widened to allow them.
CREATE TRIGGER dm_turns_verbatim BEFORE UPDATE ON dm_turns
WHEN OLD.status <> 'pending'
BEGIN
    SELECT RAISE(ABORT, 'a finished DM turn is stored verbatim');
END;

-- A round stays the round it is: later tickets may add and set columns (finality, #10), never move it.
CREATE TRIGGER rounds_fixed BEFORE UPDATE OF adventure_id, number ON rounds
WHEN NEW.adventure_id IS NOT OLD.adventure_id OR NEW.number IS NOT OLD.number
BEGIN
    SELECT RAISE(ABORT, 'a round never moves');
END;
