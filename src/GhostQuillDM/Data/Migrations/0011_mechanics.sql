-- Mechanical tags and server dice (#13, ADR-0004, ADR-0019): the DM ends a turn with tag lines; the server hides them, stores them with
-- the attempt, applies them to the character sheets when the turn becomes final, and rolls the dice for check requests.

-- The tags an attempt carries, as a JSON array (MechanicalTag), parsed from the DM's reply (or extracted by the utility model when they did
-- not parse) or from the host's edit. dm_turns.text holds the narration without them, which is all players ever see. Set when the attempt
-- settles (pending → done) or is inserted done (an edit), so dm_turns_verbatim needs no widening.
ALTER TABLE dm_turns ADD COLUMN mechanics TEXT NOT NULL DEFAULT '[]';

-- Why the attempt has no mechanics although it held something tag-like: neither parsing nor the utility model could read it
-- ('mechanics_unreadable'), an error code for the host. Never provider text.
ALTER TABLE dm_turns ADD COLUMN mechanics_error TEXT;

-- A character killed in a deadly adventure (0 HP): dead for good. It holds back for the rest of the adventure (#14 may change that).
-- In a heroic adventure a character at 0 HP is Down instead, which is derived (hp = 0), never stored.
ALTER TABLE characters ADD COLUMN dead INTEGER NOT NULL DEFAULT 0 CHECK (dead IN (0, 1));

CREATE TRIGGER characters_dead_for_good BEFORE UPDATE OF dead ON characters
WHEN OLD.dead = 1 AND NEW.dead = 0
BEGIN
    SELECT RAISE(ABORT, 'a dead character stays dead');
END;

-- The server's dice: one row per check request a player rolled for. A check request is the check tag number check_index (0-based, among the
-- turn's check tags) of dm_turn_id, the final DM turn of the round before round_id; the roll belongs to the character's action in round_id
-- and is part of the event log. d20 + the attribute's modifier against the difficulty; success when the total reaches it (no critical rules).
-- character_name, attribute and difficulty are kept as they were, like an action's character_name. AUTOINCREMENT: ids are never reused.
CREATE TABLE rolls (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    round_id       INTEGER NOT NULL REFERENCES rounds(id) ON DELETE CASCADE,
    dm_turn_id     INTEGER NOT NULL REFERENCES dm_turns(id) ON DELETE CASCADE,
    check_index    INTEGER NOT NULL CHECK (check_index >= 0),
    character_id   INTEGER REFERENCES characters(id) ON DELETE SET NULL,
    character_name TEXT    NOT NULL,
    attribute      TEXT    NOT NULL,
    difficulty     INTEGER NOT NULL,
    modifier       INTEGER NOT NULL,
    die            INTEGER NOT NULL CHECK (die BETWEEN 1 AND 20),
    total          INTEGER NOT NULL CHECK (total = die + modifier),
    success        INTEGER NOT NULL CHECK (success = (total >= difficulty)),
    rolled_at      TEXT    NOT NULL,
    UNIQUE (round_id, check_index)    -- one roll per check request
);
CREATE INDEX rolls_character ON rolls (character_id);

-- A roll belongs to the player phase: none once the round's DM turn has started.
CREATE TRIGGER rolls_closed BEFORE INSERT ON rolls
WHEN EXISTS (SELECT 1 FROM dm_turns WHERE round_id = NEW.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the round''s DM turn has started: no more rolls');
END;

-- Only a final DM turn's check request is rolled for: rolling closes the edit window first.
CREATE TRIGGER rolls_for_the_final_turn BEFORE INSERT ON rolls
WHEN NEW.dm_turn_id IS NOT (SELECT p.final_dm_turn_id FROM rounds r JOIN rounds p ON p.adventure_id = r.adventure_id AND p.number = r.number - 1
                            WHERE r.id = NEW.round_id)
BEGIN
    SELECT RAISE(ABORT, 'a roll answers a check request of the final DM turn before its round');
END;

-- Verbatim and never deleted: only deleting the adventure removes them (removing a character only clears the link).
CREATE TRIGGER rolls_verbatim BEFORE UPDATE OF round_id, dm_turn_id, check_index, character_name, attribute, difficulty, modifier, die, total,
    success, rolled_at ON rolls
BEGIN
    SELECT RAISE(ABORT, 'a roll is stored verbatim');
END;

-- Deleting the adventure cascades through its rounds one at a time, and a roll also hangs off the round before its own (dm_turn_id), so
-- the guard asks for the adventure, as rounds_never_deleted does: while it exists, no roll goes.
CREATE TRIGGER rolls_never_deleted BEFORE DELETE ON rolls
WHEN EXISTS (SELECT 1 FROM rounds r JOIN adventures a ON a.id = r.adventure_id WHERE r.id = OLD.round_id)
BEGIN
    SELECT RAISE(ABORT, 'the event log is never deleted');
END;

-- Character names are how tags find a character (ADR-0019): from now on a name holds none of [ ] | < > " (they could forge or break a tag
-- or a prompt fence) and is unique in its adventure, ignoring case. Names written before get look-alikes for those characters, and a later
-- duplicate (in the order the characters were created) gets " (2)", " (3)", … appended.
UPDATE characters SET name = replace(replace(replace(replace(replace(replace(name, '[', '［'), ']', '］'), '|', '¦'), '<', '‹'), '>', '›'), '"', '”')
WHERE name GLOB '*[][|<>"]*';

UPDATE characters SET name = characters.name || ' (' || d.n || ')'
FROM (SELECT id, ROW_NUMBER() OVER (PARTITION BY adventure_id, lower(name) ORDER BY id) AS n FROM characters) AS d
WHERE d.id = characters.id AND d.n > 1;
