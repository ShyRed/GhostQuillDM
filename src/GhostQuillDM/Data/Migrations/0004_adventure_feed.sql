-- The adventure feed (ADR-0013): every persisted event the host and players see live, replayable after any event id.
-- It is not the event log of rounds (ADR-0001): the DM's prompts are never built from this table, so OOC chat, which
-- lives only here, never reaches the DM (docs/spec.md §5).
CREATE TABLE feed_events (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,   -- the SSE event id: increases across the whole server, never reused
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    type         TEXT    NOT NULL,                    -- the SSE event name, e.g. 'ooc'
    data         TEXT    NOT NULL,                    -- the SSE data: a self-contained JSON payload, never changed later
    live_key     TEXT,                                -- the live text (e.g. a streamed DM turn) this event finishes, if any
    created_at   TEXT    NOT NULL
);
CREATE INDEX feed_events_adventure ON feed_events (adventure_id, id);
