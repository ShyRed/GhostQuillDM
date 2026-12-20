-- The edit window and final DM turns (#10, ADR-0017): the host can regenerate or edit the latest DM turn until the first action of
-- the next round arrives; then that turn is final. Nothing settled is ever changed: a regeneration or an edit is a new attempt, and
-- the round's DM turn stays its newest attempt with status 'done' (ADR-0014). Older finished attempts are superseded, kept as they are.

-- How an attempt came about: 'generated' (the first generation, or the host starting a failed turn again), 'regenerated' (the host
-- asked for a new version during the edit window; it streams like any DM turn) or 'edited' (the host's own text, stored verbatim and
-- 'done' at once, without an LLM call). Set when the attempt is added, so dm_turns_verbatim needs no widening.
ALTER TABLE dm_turns ADD COLUMN kind TEXT NOT NULL DEFAULT 'generated' CHECK (kind IN ('generated', 'regenerated', 'edited'));

-- Finality, set once when the edit window closes (the first action of the next round, the next round's DM turn starting with everyone
-- holding back, or finishing the adventure): the attempt that became final, which is the round's DM turn then, and when.
-- No REFERENCES clause: dm_turns references rounds, and the adventure's delete cascades to both; the triggers below check it.
ALTER TABLE rounds ADD COLUMN final_dm_turn_id INTEGER;
ALTER TABLE rounds ADD COLUMN final_at TEXT CHECK ((final_at IS NULL) = (final_dm_turn_id IS NULL));

-- The "turn final" outbox (ADR-0017): when a round's DM turn becomes final, the same transaction adds one job per registered hook
-- (e.g. #13's mechanics, #17's Archivist), keyed by (round, hook). A dispatcher runs each adventure's jobs per hook strictly in round
-- order. 'pending': waiting to run (again, at next_attempt_at after a failure); 'running': the hook started background work that
-- has not recorded its result yet (it must within GhostQuill:TurnFinalLeaseTimeout, or the job is tried again); 'done': the hook's effect is recorded (a hook's database work commits with this mark); 'failed':
-- given up after the last attempt, kept for admins with its error code (never player or provider text). It holds back that hook's
-- later rounds of the adventure.
CREATE TABLE turn_final_jobs (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id    INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round_id        INTEGER NOT NULL REFERENCES rounds(id) ON DELETE CASCADE,
    round           INTEGER NOT NULL,
    hook            TEXT    NOT NULL,
    state           TEXT    NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'done', 'failed')),
    attempts        INTEGER NOT NULL DEFAULT 0,
    last_error      TEXT,
    next_attempt_at TEXT,
    running_since   TEXT,                -- running: when the run started its background work (its lease counts from here)
    created_at      TEXT    NOT NULL,
    finished_at     TEXT,
    UNIQUE (round_id, hook)
);
CREATE INDEX turn_final_jobs_open ON turn_final_jobs (adventure_id, hook, round) WHERE state <> 'done';

-- A job belongs to a final round.
CREATE TRIGGER turn_final_jobs_for_final_rounds BEFORE INSERT ON turn_final_jobs
WHEN (SELECT final_dm_turn_id FROM rounds WHERE id = NEW.round_id) IS NULL
BEGIN
    SELECT RAISE(ABORT, 'turn final jobs belong to a final DM turn');
END;

-- What the DM read of each action of the round when it wrote an attempt (#23's reading rule): the full text or the condensed version,
-- whole or cut with the marker. Written in the transaction that stores the attempt as done; edited attempts have none.
CREATE TABLE dm_turn_reads (
    dm_turn_id INTEGER NOT NULL REFERENCES dm_turns(id) ON DELETE CASCADE,
    action_id  INTEGER NOT NULL REFERENCES actions(id) ON DELETE CASCADE,
    reading    TEXT    NOT NULL CHECK (reading IN ('full', 'full_cut', 'condensed', 'condensed_cut')),
    PRIMARY KEY (dm_turn_id, action_id)
);

-- Rounds already played are final up to the one whose next round has an action or a DM turn, and in a finished adventure its last
-- written round too (the rules from now on). They get no turn final jobs: nothing was attached to the hook before #10.
UPDATE rounds SET
    final_dm_turn_id = (SELECT d.id FROM dm_turns d WHERE d.round_id = rounds.id AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1),
    final_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
WHERE EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = rounds.id AND d.status = 'done')
  AND (EXISTS (SELECT 1 FROM rounds n WHERE n.adventure_id = rounds.adventure_id AND n.number = rounds.number + 1
               AND (EXISTS (SELECT 1 FROM actions a WHERE a.round_id = n.id) OR EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = n.id)))
       OR (SELECT state FROM adventures WHERE id = rounds.adventure_id) = 'finished');

-- Final once, for good (final_at goes with final_dm_turn_id: the CHECK above).
CREATE TRIGGER rounds_final_once BEFORE UPDATE OF final_dm_turn_id, final_at ON rounds
WHEN OLD.final_dm_turn_id IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'a final DM turn stays final');
END;

-- Only the round's DM turn becomes final: its newest done attempt, while no attempt of the round is still being written.
CREATE TRIGGER rounds_final_is_the_turn BEFORE UPDATE OF final_dm_turn_id ON rounds
WHEN NEW.final_dm_turn_id IS NOT NULL AND (NEW.final_at IS NULL
    OR NEW.final_dm_turn_id IS NOT (SELECT d.id FROM dm_turns d WHERE d.round_id = NEW.id AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1)
    OR EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = NEW.id AND d.status = 'pending'))
BEGIN
    SELECT RAISE(ABORT, 'only the round''s current DM turn becomes final');
END;


-- A final turn gets no new attempt (no regeneration, no edit, no retry).
CREATE TRIGGER dm_turns_closed_when_final BEFORE INSERT ON dm_turns
WHEN (SELECT final_dm_turn_id FROM rounds WHERE id = NEW.round_id) IS NOT NULL
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn is final');
END;

-- A round's DM turn starts only once the turn before it is final: its first action, or the forced start, closed the window.
CREATE TRIGGER dm_turns_after_final BEFORE INSERT ON dm_turns
WHEN NEW.kind = 'generated' AND EXISTS (SELECT 1 FROM rounds r JOIN rounds p ON p.adventure_id = r.adventure_id AND p.number = r.number - 1
                                        WHERE r.id = NEW.round_id AND p.final_dm_turn_id IS NULL)
BEGIN
    SELECT RAISE(ABORT, 'the DM turn before this round is still in its edit window');
END;

-- A regeneration or an edit replaces a turn that was written: the round has a done attempt.
CREATE TRIGGER dm_turns_rewrite_needs_a_turn BEFORE INSERT ON dm_turns
WHEN NEW.kind <> 'generated' AND NOT EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = NEW.round_id AND d.status = 'done')
BEGIN
    SELECT RAISE(ABORT, 'only a written DM turn can be regenerated or edited');
END;

-- The next round's first action closes the window, so the turn before it is final first; and no action lands while it is regenerated.
CREATE TRIGGER actions_after_final BEFORE INSERT ON actions
WHEN EXISTS (SELECT 1 FROM rounds r JOIN rounds p ON p.adventure_id = r.adventure_id AND p.number = r.number - 1
             WHERE r.id = NEW.round_id AND p.final_dm_turn_id IS NULL)
BEGIN
    SELECT RAISE(ABORT, 'the DM turn before this round is still in its edit window');
END;

-- What the DM read is written with the attempt it read for, and never changes.
CREATE TRIGGER dm_turn_reads_with_the_attempt BEFORE INSERT ON dm_turn_reads
WHEN (SELECT status FROM dm_turns WHERE id = NEW.dm_turn_id) IS NOT 'pending'
BEGIN
    SELECT RAISE(ABORT, 'what the DM read is recorded with its attempt');
END;

CREATE TRIGGER dm_turn_reads_verbatim BEFORE UPDATE ON dm_turn_reads
BEGIN
    SELECT RAISE(ABORT, 'what the DM read is stored verbatim');
END;

CREATE TRIGGER dm_turn_reads_never_deleted BEFORE DELETE ON dm_turn_reads
WHEN EXISTS (SELECT 1 FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE d.id = OLD.dm_turn_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;
