-- DM failures (#11, ADR-0014, ADR-0015): a DM call that fails with a transient error is tried once more by itself, as a new attempt at
-- the round's DM turn, of the same kind as the failed one ('generated' or 'regenerated'). The failed attempt keeps its error code
-- (dm_turns.error); the new one says that it is the automatic retry. Set when the attempt is added, so dm_turns_verbatim needs no
-- widening. The host's Retry after a second failure is an ordinary attempt (auto_retry = 0), which may itself be retried once.
ALTER TABLE dm_turns ADD COLUMN auto_retry INTEGER NOT NULL DEFAULT 0 CHECK (auto_retry IN (0, 1));

-- An automatic retry follows a failed attempt of the same round and kind that was not itself one: once, never in a chain, never an edit.
CREATE TRIGGER dm_turns_auto_retry_once BEFORE INSERT ON dm_turns
WHEN NEW.auto_retry = 1 AND (NEW.kind = 'edited' OR NOT EXISTS (
    SELECT 1 FROM dm_turns d
    WHERE d.round_id = NEW.round_id AND d.attempt = NEW.attempt - 1 AND d.status = 'failed' AND d.kind = NEW.kind AND d.auto_retry = 0))
BEGIN
    SELECT RAISE(ABORT, 'an automatic retry follows one failed attempt');
END;
