-- Adventures, their players and join requests (docs/spec.md §3)
-- AUTOINCREMENT: an id is never handed out again after a delete, so links, queues and streams keyed by it cannot
-- end up at a different adventure.
CREATE TABLE adventures (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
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

-- Players: approved joiners, and the host once they have a character (AdventureStore.AddHostAsPlayerAsync, #6)
CREATE TABLE adventure_players (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    joined_at    TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, user_id)
);
CREATE INDEX adventure_players_user ON adventure_players (user_id);

-- Join requests waiting for the host; approving one moves the user to adventure_players
CREATE TABLE join_requests (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    requested_at TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, user_id)
);
CREATE INDEX join_requests_user ON join_requests (user_id);

-- The max players ceiling lives in `settings` under 'max_players_ceiling'; without a row it is
-- SettingsStore.DefaultMaxPlayersCeiling.
