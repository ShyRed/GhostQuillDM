-- Entity cards (#18, spec §6, ADR-0001, ADR-0023): the DM's record of one NPC, place, item, faction or quest, with a name and aliases it is
-- recognised by. The Archivist creates and changes them after each final round; a character turned into an NPC (#14) seeds one. A card's
-- state is never edited in place: every value it has had is a row with its round, so superseded values stay and "the card as of round n"
-- can be read (ADR-0001). Times are ISO 8601 in UTC.

-- A card's identity: the round it was created in and where it came from. 'archivist': created by the Archivist from that round, so a
-- rebuild from that round drops it (unless it holds values not derived from a dropped round, below). 'character': seeded from a character
-- turned into an NPC (character_id), not derived by the Archivist, so a rebuild keeps it. Its name, kind and the rest are values (below).
CREATE TABLE entity_cards (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round        INTEGER NOT NULL CHECK (round >= 0),
    origin       TEXT    NOT NULL CHECK (origin IN ('archivist', 'character')),
    character_id INTEGER REFERENCES characters(id) ON DELETE SET NULL,
    created_at   TEXT    NOT NULL
);
CREATE INDEX entity_cards_adventure ON entity_cards (adventure_id, round);
CREATE UNIQUE INDEX entity_cards_one_per_character ON entity_cards (character_id) WHERE character_id IS NOT NULL;

-- A card's values, one row per value it was given: its field, the value, the round, and whether it is pinned. A field's value is its
-- newest row (by round, then id); older rows are its history and are never updated. aliases holds the whole alias list after the change,
-- one alias per line. round_id names the archived round that derived the row (a rebuild of that round drops it); NULL for a row that
-- no Archivist pass derived (a seeded card's values, and the host's edits from #22), which a rebuild keeps. pinned: the host set the value
-- by hand (#22); the Archivist never changes a field whose newest value is pinned.
CREATE TABLE card_values (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    card_id    INTEGER NOT NULL REFERENCES entity_cards(id) ON DELETE CASCADE,
    round_id   INTEGER REFERENCES round_archives(round_id) ON DELETE CASCADE,
    round      INTEGER NOT NULL CHECK (round >= 0),
    field      TEXT    NOT NULL CHECK (field IN ('name', 'kind', 'aliases', 'description', 'visibility', 'status')),
    value      TEXT    NOT NULL,
    pinned     INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1)),
    source     TEXT    NOT NULL CHECK (source IN ('archivist', 'character', 'host')),
    created_at TEXT    NOT NULL,
    CHECK (field <> 'kind' OR value IN ('npc', 'place', 'item', 'faction', 'quest')),
    CHECK (field <> 'visibility' OR value IN ('public', 'dm_only')),
    CHECK (field <> 'status' OR value IN ('active', 'retired')),
    CHECK (field <> 'name' OR value <> ''),
    CHECK ((source = 'archivist') = (round_id IS NOT NULL))
);
CREATE INDEX card_values_card ON card_values (card_id, field, round, id);

-- A card's notes, appended and never changed, each with its round and visibility ('dm_only' keeps it from players, #22). round_id as for
-- values: NULL for a note no Archivist pass derived.
CREATE TABLE card_notes (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    card_id    INTEGER NOT NULL REFERENCES entity_cards(id) ON DELETE CASCADE,
    round_id   INTEGER REFERENCES round_archives(round_id) ON DELETE CASCADE,
    round      INTEGER NOT NULL CHECK (round >= 0),
    text       TEXT    NOT NULL CHECK (text <> ''),
    visibility TEXT    NOT NULL CHECK (visibility IN ('public', 'dm_only')),
    source     TEXT    NOT NULL CHECK (source IN ('archivist', 'character', 'host')),
    created_at TEXT    NOT NULL,
    CHECK ((source = 'archivist') = (round_id IS NOT NULL))
);
CREATE INDEX card_notes_card ON card_notes (card_id, round, id);

-- Superseded values are kept, never overwritten (ADR-0001): values and notes are only ever added, or dropped by a rebuild. A card's
-- identity never changes either; only its character link may become NULL when the character is deleted with its adventure.
CREATE TRIGGER card_values_verbatim BEFORE UPDATE ON card_values
BEGIN
    SELECT RAISE(ABORT, 'a card keeps its history');
END;

CREATE TRIGGER card_notes_verbatim BEFORE UPDATE ON card_notes
BEGIN
    SELECT RAISE(ABORT, 'a card keeps its history');
END;

CREATE TRIGGER entity_cards_verbatim BEFORE UPDATE OF id, adventure_id, round, origin, created_at ON entity_cards
BEGIN
    SELECT RAISE(ABORT, 'a card keeps its history');
END;
