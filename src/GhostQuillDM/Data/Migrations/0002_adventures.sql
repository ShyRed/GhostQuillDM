-- Adventures, their players and join requests (docs/spec.md §3)
CREATE TABLE adventures (
    id               INTEGER PRIMARY KEY,
    host_id          INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    title            TEXT    NOT NULL,
    state            TEXT    NOT NULL DEFAULT 'setup' CHECK (state IN ('setup', 'active', 'paused', 'finished')),
    language         TEXT    NOT NULL CHECK (language IN ('de', 'en')),   -- adventure language, fixed at creation
    premise          TEXT    NOT NULL DEFAULT '',
    genre            TEXT    NOT NULL DEFAULT '',
    tone             TEXT    NOT NULL DEFAULT '',
    lines            TEXT    NOT NULL DEFAULT '',
    veils            TEXT    NOT NULL DEFAULT '',
    provider_id      INTEGER REFERENCES providers(id) ON DELETE SET NULL,
    death_mode       TEXT    NOT NULL DEFAULT 'heroic' CHECK (death_mode IN ('heroic', 'deadly')),
    attribute_min    INTEGER NOT NULL DEFAULT -2,
    attribute_max    INTEGER NOT NULL DEFAULT 3,
    max_players      INTEGER NOT NULL,
    invite_code      TEXT    NOT NULL UNIQUE,   -- upper case, no separator; regenerating replaces it
    created_at       TEXT    NOT NULL
);
CREATE INDEX adventures_host ON adventures (host_id);

-- The adventure's attribute list, in the host's order
CREATE TABLE adventure_attributes (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    position     INTEGER NOT NULL,
    name         TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, position)
);

-- Players (the host included) and pending join requests
CREATE TABLE adventure_members (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    status       TEXT    NOT NULL CHECK (status IN ('pending', 'player')),
    requested_at TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, user_id)
);
CREATE INDEX adventure_members_user ON adventure_members (user_id);

-- Highest max players a host may choose (admin setting)
INSERT INTO settings (key, value) VALUES ('max_players_ceiling', '6');
