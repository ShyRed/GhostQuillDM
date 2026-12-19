-- Users and accounts (docs/spec.md §2)
CREATE TABLE users (
    id                   INTEGER PRIMARY KEY,
    username             TEXT    NOT NULL,
    username_key         TEXT    NOT NULL UNIQUE,   -- upper-cased (invariant) for case-insensitive uniqueness
    password_hash        TEXT    NOT NULL,
    is_admin             INTEGER NOT NULL DEFAULT 0,
    status               TEXT    NOT NULL CHECK (status IN ('pending', 'active', 'locked')),
    must_change_password INTEGER NOT NULL DEFAULT 0,
    ui_language          TEXT    NOT NULL DEFAULT 'en',
    security_stamp       TEXT    NOT NULL,          -- changes on password change, lock and reset; invalidates sessions
    created_at           TEXT    NOT NULL
);

-- Server-wide settings as key/value pairs
CREATE TABLE settings (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);
INSERT INTO settings (key, value) VALUES ('registration_open', 'true');

-- LLM providers (docs/spec.md §7); API keys are encrypted with Data Protection
CREATE TABLE providers (
    id                INTEGER PRIMARY KEY,
    name              TEXT    NOT NULL,
    base_url          TEXT    NOT NULL,
    api_key_protected TEXT,
    narration_model   TEXT    NOT NULL,
    utility_model     TEXT,
    context_size      INTEGER NOT NULL DEFAULT 8192,
    max_parallel      INTEGER NOT NULL DEFAULT 1,
    created_at        TEXT    NOT NULL
);
