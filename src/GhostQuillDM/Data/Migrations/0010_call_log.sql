-- The call log (#16, ADR-0020): every LLM call, with its full request messages and reply, kept for the admin's retention (settings key
-- call_log_retention_days, default 30) and then pruned. Deleting an adventure deletes its entries. provider_id has no foreign key: an
-- entry outlives a deleted provider, and keeps the provider's name as it was (SQLite hands a deleted provider's id to the next one).
-- Times are ISO 8601 in UTC, so text order is time order.
CREATE TABLE call_log (
    id                INTEGER PRIMARY KEY,
    at                TEXT    NOT NULL,                 -- when the call left the provider's queue
    provider_id       INTEGER NOT NULL,
    provider_name     TEXT    NOT NULL,
    adventure_id      INTEGER REFERENCES adventures (id) ON DELETE CASCADE,  -- NULL: an admin's provider test
    purpose           TEXT    NOT NULL,                 -- dm_turn, regeneration, opening, bible, condense, provider_test, or a JSON chat's own
    round             INTEGER,
    attempt           INTEGER,
    retry             INTEGER NOT NULL DEFAULT 0 CHECK (retry IN (0, 1)),  -- the automatic retry, or a JSON chat's retry with the validation error
    json_mode         TEXT CHECK (json_mode IN ('json_schema', 'json_object', 'prompt')),  -- NULL: streamed text
    requested_model   TEXT    NOT NULL,
    answering_model   TEXT,                             -- the response's model; differs from the requested one when the server substituted
    messages          TEXT    NOT NULL,                 -- the request's messages as a JSON array of {role, content}
    max_tokens        INTEGER,
    response          TEXT    NOT NULL DEFAULT '',
    reasoning         TEXT,                             -- a reasoning model's reasoning_content
    finish_reason     TEXT,
    prompt_tokens     INTEGER,
    completion_tokens INTEGER,                          -- includes reasoning tokens
    reasoning_tokens  INTEGER,
    usage_estimated   INTEGER NOT NULL DEFAULT 0 CHECK (usage_estimated IN (0, 1)),  -- the server sent no usage: estimated from characters
    latency_ms        INTEGER NOT NULL,
    first_token_ms    INTEGER,
    queued_ms         INTEGER NOT NULL DEFAULT 0,
    outcome           TEXT    NOT NULL,                 -- ok, an error code, cancelled or json_mode_unsupported
    http_status       INTEGER,
    error             TEXT                              -- the provider's error message (remote text, never in the application log)
);

CREATE INDEX call_log_by_adventure ON call_log (adventure_id, id);
CREATE INDEX call_log_by_time ON call_log (at);

-- Token totals per adventure, added to with every entry and never pruned, for the usage display (#29).
CREATE TABLE adventure_usage (
    adventure_id      INTEGER PRIMARY KEY REFERENCES adventures (id) ON DELETE CASCADE,
    calls             INTEGER NOT NULL DEFAULT 0,
    prompt_tokens     INTEGER NOT NULL DEFAULT 0,
    completion_tokens INTEGER NOT NULL DEFAULT 0,
    reasoning_tokens  INTEGER NOT NULL DEFAULT 0,
    estimated_calls   INTEGER NOT NULL DEFAULT 0      -- calls whose tokens are estimated, not reported by the server
);
