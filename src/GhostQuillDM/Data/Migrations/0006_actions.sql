-- The player phase (#9): the players' actions, part of the event log (ADR-0001, ADR-0003, ADR-0015).

-- One row per character and round: the character's action, written and edited by its player during the round's player
-- phase, or 'holding_back' when the DM turn began without one (recorded then, so the event log says what every character with
-- a player did in the round). Once the round's DM turn has started (it has an attempt in dm_turns), the round's actions are
-- final: no row is added, and none changes (triggers below). Verbatim and never deleted: only deleting the adventure removes
-- them.
-- character_id is a real foreign key; ON DELETE SET NULL keeps the action if a character is ever removed, and character_name
-- keeps the name it had when the action was last written, which the prompts and the feed show. No user id is stored: the
-- character's player is whoever plays it, and users.id is reused after a delete.
-- Later tickets add columns: a condensed text (#23) and a check request's roll (#13); they are set before the DM turn starts
-- or must widen actions_verbatim on purpose.
-- AUTOINCREMENT: ids are never reused.
CREATE TABLE actions (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    round_id       INTEGER NOT NULL REFERENCES rounds(id) ON DELETE CASCADE,
    character_id   INTEGER REFERENCES characters(id) ON DELETE SET NULL,
    character_name TEXT    NOT NULL,
    kind           TEXT    NOT NULL CHECK (kind IN ('action', 'holding_back')),
    text           TEXT    NOT NULL DEFAULT '',     -- action: exactly as the player wrote it; holding_back: empty
    created_at     TEXT    NOT NULL,
    updated_at     TEXT    NOT NULL,                -- the player's last edit
    CHECK ((kind = 'action' AND text <> '') OR (kind = 'holding_back' AND text = ''))
);
-- One action per character and round. NULLs (a removed character) do not collide.
CREATE UNIQUE INDEX actions_per_character ON actions (round_id, character_id);
CREATE INDEX actions_character ON actions (character_id);

CREATE TRIGGER actions_never_deleted BEFORE DELETE ON actions
WHEN EXISTS (SELECT 1 FROM rounds WHERE id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;

-- The player phase ends when the round's DM turn starts: its first attempt is written in the same transaction as the
-- holding-back rows, after them.
CREATE TRIGGER actions_closed BEFORE INSERT ON actions
WHEN EXISTS (SELECT 1 FROM dm_turns WHERE round_id = NEW.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn has started: its actions are final');
END;

CREATE TRIGGER actions_verbatim BEFORE UPDATE OF kind, text, character_name, created_at, updated_at ON actions
WHEN EXISTS (SELECT 1 FROM dm_turns WHERE round_id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn has started: its actions are final');
END;

-- An action stays in its round and with its character; only removing the character clears the link (ON DELETE SET NULL).
CREATE TRIGGER actions_fixed BEFORE UPDATE OF round_id, character_id ON actions
WHEN NEW.round_id IS NOT OLD.round_id OR (NEW.character_id IS NOT OLD.character_id AND NEW.character_id IS NOT NULL)
BEGIN
    SELECT RAISE(ABORT, 'an action never moves');
END;

-- From now on a round's row is opened when the DM turn before it is stored: its created_at is when its player phase opened
-- (turn deadlines, #12, count from it). Adventures already under way get theirs now.
INSERT INTO rounds (adventure_id, number, created_at)
SELECT r.adventure_id, r.number + 1, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
FROM rounds r JOIN adventures a ON a.id = r.adventure_id
WHERE a.state IN ('active', 'paused')
  AND r.number = (SELECT MAX(number) FROM rounds WHERE adventure_id = r.adventure_id)
  AND EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = r.id AND d.status = 'done');
