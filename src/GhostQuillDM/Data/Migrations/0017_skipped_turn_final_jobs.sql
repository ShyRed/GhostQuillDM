-- #30: an admin may retry or skip a turn final job that was given up (ADR-0017). A skipped job is settled like a done one, so the hook's later
-- rounds of the adventure run, but its effect never happened: for the mechanics that round's tags are never applied, for the Archivist that
-- round has no memory until a rebuild queues it again. A retried job keeps counting its tries (a run stays identified by job and try) and gets
-- a fresh budget of tries counted from retry_base. SQLite cannot widen a CHECK, so the table is rebuilt with the same rows, ids and index, and
-- the trigger that ties a job to a final round is made again.
CREATE TABLE turn_final_jobs_new (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id    INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round_id        INTEGER NOT NULL REFERENCES rounds(id) ON DELETE CASCADE,
    round           INTEGER NOT NULL,
    hook            TEXT    NOT NULL,
    state           TEXT    NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'done', 'failed', 'skipped')),
    attempts        INTEGER NOT NULL DEFAULT 0,
    retry_base      INTEGER NOT NULL DEFAULT 0 CHECK (retry_base >= 0),  -- tries before the admin's latest retry; the budget counts from here
    last_error      TEXT,
    next_attempt_at TEXT,
    running_since   TEXT,                -- running: when the run started its background work (its lease counts from here)
    created_at      TEXT    NOT NULL,
    finished_at     TEXT,                -- done, failed (given up) or skipped: when
    UNIQUE (round_id, hook)
);
INSERT INTO turn_final_jobs_new (id, adventure_id, round_id, round, hook, state, attempts, last_error, next_attempt_at, running_since, created_at, finished_at)
SELECT id, adventure_id, round_id, round, hook, state, attempts, last_error, next_attempt_at, running_since, created_at, finished_at FROM turn_final_jobs;
-- Ids are never reused: the new table goes on counting from where the old one stopped, even past rows deleted since (a rebuild deletes jobs).
UPDATE sqlite_sequence SET seq = (SELECT seq FROM sqlite_sequence WHERE name = 'turn_final_jobs')
WHERE name = 'turn_final_jobs_new' AND EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'turn_final_jobs');
INSERT INTO sqlite_sequence (name, seq)
SELECT 'turn_final_jobs_new', seq FROM sqlite_sequence
WHERE name = 'turn_final_jobs' AND NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = 'turn_final_jobs_new');
DROP TABLE turn_final_jobs;
ALTER TABLE turn_final_jobs_new RENAME TO turn_final_jobs;

-- Open jobs: neither done nor skipped (the dispatcher's round-order check reads them).
CREATE INDEX turn_final_jobs_open ON turn_final_jobs (adventure_id, hook, round) WHERE state NOT IN ('done', 'skipped');

-- A job belongs to a final round.
CREATE TRIGGER turn_final_jobs_for_final_rounds BEFORE INSERT ON turn_final_jobs
WHEN (SELECT final_dm_turn_id FROM rounds WHERE id = NEW.round_id) IS NULL
BEGIN
    SELECT RAISE(ABORT, 'turn final jobs belong to a final DM turn');
END;
