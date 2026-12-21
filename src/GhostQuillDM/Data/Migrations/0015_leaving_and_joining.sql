-- Leaving, kicking and joining mid-adventure (#14, docs/spec.md §3 and §4, ADR-0022).

-- Where a character stands: 'playing' (its player plays it, user_id set; a dead one too, until its player builds a new character),
-- 'written_out' (it has no player any more and leaves the story) or 'npc' (it has no player any more and the DM voices it). Only a
-- playing character has a player: leaving, being kicked, a new character after death and a deleted user all clear user_id. So
-- UNIQUE (adventure_id, user_id) of 0003 now means one *current* character per player (NULLs never collide), and a player who
-- rejoins, or whose character died, builds a new one. The constraint itself stays: changing it would rebuild the table, which the
-- migrator cannot do safely inside its transaction (the foreign keys of actions, rolls and the sheet lists point at it).
ALTER TABLE characters ADD COLUMN status TEXT NOT NULL DEFAULT 'playing' CHECK (status IN ('playing', 'written_out', 'npc'));

-- Who played it before it lost its player (shown on its sheet). NULL for characters still played, and once that user is deleted.
ALTER TABLE characters ADD COLUMN former_user_id INTEGER REFERENCES users(id) ON DELETE SET NULL;

-- Why it lost its player: 'left', 'kicked', 'dead' (its player built a new character after its death) or 'deleted' (the user was).
ALTER TABLE characters ADD COLUMN departure TEXT CHECK (departure IN ('left', 'kicked', 'dead', 'deleted'));

-- The round whose DM turn is told about the character (ADR-0022): the round whose DM turn had not started when it happened (the next
-- one while a DM turn is being written; 0 in Setup, which the opening shows as it is and tells nothing). joined_round: it joined, and the
-- DM introduces it. left_round: it lost its player, and the DM writes it out or keeps it as an NPC; until that round's DM turn starts the
-- host may still switch between the two. died_round: its player let it die while it was Down in a heroic adventure, and the DM narrates
-- its death.
ALTER TABLE characters ADD COLUMN joined_round INTEGER CHECK (joined_round >= 0);
ALTER TABLE characters ADD COLUMN left_round INTEGER CHECK (left_round >= 0);
ALTER TABLE characters ADD COLUMN died_round INTEGER CHECK (died_round >= 0);

-- Characters whose player's user was deleted before this migration are written out; the DM was never told, and is not now (no left_round).
UPDATE characters SET status = 'written_out', departure = 'deleted' WHERE user_id IS NULL;

-- Users the host kicked and blocked from asking to join again; the host clears it. Deleting the user or the adventure removes the row.
CREATE TABLE adventure_blocks (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    blocked_at   TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, user_id)
);
CREATE INDEX adventure_blocks_user ON adventure_blocks (user_id);

-- A player who leaves (or is kicked, or whose user is deleted) takes their unrevealed part of the open round with them: their action and
-- their rolls, which only they had seen, are deleted and never revealed. Until the round's DM turn starts they are not part of the event
-- log yet; afterwards they are, and stay verbatim and never deleted.
DROP TRIGGER actions_never_deleted;
CREATE TRIGGER actions_never_deleted BEFORE DELETE ON actions
WHEN EXISTS (SELECT 1 FROM rounds WHERE id = OLD.round_id) AND EXISTS (SELECT 1 FROM dm_turns WHERE round_id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;

DROP TRIGGER rolls_never_deleted;
CREATE TRIGGER rolls_never_deleted BEFORE DELETE ON rolls
WHEN EXISTS (SELECT 1 FROM rounds r JOIN adventures a ON a.id = r.adventure_id WHERE r.id = OLD.round_id)
  AND EXISTS (SELECT 1 FROM dm_turns WHERE round_id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;
