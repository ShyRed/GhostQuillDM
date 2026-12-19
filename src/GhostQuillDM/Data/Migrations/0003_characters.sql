-- Characters and their sheets (docs/spec.md §4)

-- Max HP per adventure, set by the host in Setup; every character starts with it
ALTER TABLE adventures ADD COLUMN max_hp INTEGER NOT NULL DEFAULT 10;

-- One character per player per adventure. Name, concept, appearance and background are the player's; the DM changes
-- HP, conditions, inventory and notes (#13). A portrait can be added later as another column.
-- Deleting the user keeps the character, without a player (user_id NULL): the story and the event log still refer to it,
-- and #14 decides how it is written out or becomes an NPC. NULLs do not collide in the UNIQUE constraint.
-- AUTOINCREMENT: ids are never reused, so links and (later) mechanical tags keyed by them cannot hit another character.
CREATE TABLE characters (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER REFERENCES users(id) ON DELETE SET NULL,
    name         TEXT    NOT NULL,
    concept      TEXT    NOT NULL DEFAULT '',
    appearance   TEXT    NOT NULL DEFAULT '',
    background   TEXT    NOT NULL DEFAULT '',
    hp           INTEGER NOT NULL,
    max_hp       INTEGER NOT NULL,
    notes        TEXT    NOT NULL DEFAULT '',
    created_at   TEXT    NOT NULL,
    updated_at   TEXT    NOT NULL,
    UNIQUE (adventure_id, user_id)
);
CREATE INDEX characters_user ON characters (user_id);

-- The character's attribute values, one per attribute of the adventure, in the adventure's order at creation
CREATE TABLE character_attributes (
    character_id INTEGER NOT NULL REFERENCES characters(id) ON DELETE CASCADE,
    position     INTEGER NOT NULL,
    name         TEXT    NOT NULL,
    value        INTEGER NOT NULL,
    PRIMARY KEY (character_id, position)
);

-- Conditions (e.g. "poisoned") and inventory items, in the order they were gained; the DM changes them (#13)
CREATE TABLE character_conditions (
    character_id INTEGER NOT NULL REFERENCES characters(id) ON DELETE CASCADE,
    position     INTEGER NOT NULL,
    name         TEXT    NOT NULL,
    PRIMARY KEY (character_id, position)
);

CREATE TABLE character_items (
    character_id INTEGER NOT NULL REFERENCES characters(id) ON DELETE CASCADE,
    position     INTEGER NOT NULL,
    name         TEXT    NOT NULL,
    PRIMARY KEY (character_id, position)
);
