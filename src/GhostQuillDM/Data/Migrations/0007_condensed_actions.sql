-- Condensed actions (#23, ADR-0016): an action longer than the DM reads gets a shorter version, made in the background by the
-- provider's utility model or written by its author, which the DM reads in place of the full text. The full text stays as it is
-- (the event log, ADR-0001).

-- version: bumped whenever the text changes or condensing starts again. A condense job carries the version it was made from, and
-- its result is recorded only while the action still has that version and is still waiting for it, so the DM never reads a
-- condensed text made from an earlier version of the action.
ALTER TABLE actions ADD COLUMN version INTEGER NOT NULL DEFAULT 1;

-- condensed_state: 'none' (short enough, or holding back), 'pending' (a condense job is running), 'done' (made by the utility
-- model), 'failed' (condensed_error says why; the DM reads the full text, cut) or 'author' (written by the action's author).
ALTER TABLE actions ADD COLUMN condensed_state TEXT NOT NULL DEFAULT 'none'
    CHECK (condensed_state IN ('none', 'pending', 'done', 'failed', 'author') AND (kind = 'action' OR condensed_state = 'none'));

-- The condensed text: there exactly when condensed_state is 'done' or 'author'.
ALTER TABLE actions ADD COLUMN condensed_text TEXT
    CHECK ((condensed_text IS NOT NULL) = (condensed_state IN ('done', 'author')));

-- Why condensing failed (an error code), only when condensed_state is 'failed'.
ALTER TABLE actions ADD COLUMN condensed_error TEXT
    CHECK ((condensed_error IS NOT NULL) = (condensed_state = 'failed'));

-- condense_resumed: 1 once a condense job cut short by a server stop has been started again at the next start; a job cut short a
-- second time fails instead (interrupted). A new job (an edit, a retry by saving again) resets it.
ALTER TABLE actions ADD COLUMN condense_resumed INTEGER NOT NULL DEFAULT 0 CHECK (condense_resumed IN (0, 1));

-- No backfill: long actions already submitted in an open round keep 'none' and are condensed the next time they are saved.

-- The version belongs to the text: final with it once the round's DM turn has started.
DROP TRIGGER actions_verbatim;
CREATE TRIGGER actions_verbatim BEFORE UPDATE OF kind, text, character_name, created_at, updated_at, version ON actions
WHEN EXISTS (SELECT 1 FROM dm_turns WHERE round_id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn has started: its actions are final');
END;

-- The condensed version is final too once the DM turn has started, with one exception: a condense job still running then may
-- settle it once (pending → done or failed), because the turn waits for it before the DM reads the round (ADR-0016).
CREATE TRIGGER actions_condensed_final BEFORE UPDATE OF condensed_state, condensed_text, condensed_error ON actions
WHEN EXISTS (SELECT 1 FROM dm_turns WHERE round_id = OLD.round_id)
  AND NOT (OLD.condensed_state = 'pending' AND NEW.condensed_state IN ('done', 'failed'))
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn has started: its actions are final');
END;
