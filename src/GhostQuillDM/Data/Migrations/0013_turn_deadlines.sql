-- Turn deadlines (#12, docs/spec.md §5): an optional time per player phase, after which the DM turn starts as if the host forced it.

-- The host's turn deadline in seconds, or none (NULL). The server checks its range (5 minutes to 14 days; a lower minimum only for
-- tests, GhostQuill:TurnDeadlineMinimum); the database only that it is positive.
ALTER TABLE adventures ADD COLUMN turn_deadline_seconds INTEGER CHECK (turn_deadline_seconds IS NULL OR turn_deadline_seconds > 0);

-- When the adventure was last paused, while it is Paused (NULL otherwise): a pause stops the deadline's clock, and resuming adds the
-- time it stood still to the newest round's paused_ms.
ALTER TABLE adventures ADD COLUMN paused_at TEXT;

-- How long the round's player phase stood still, in milliseconds: while the adventure was Paused, and while the DM turn before it was
-- regenerated (the players cannot act then either). The deadline passes at created_at (when the phase opened) + the turn deadline +
-- paused_ms; while the clock stands still, the time left is what it was when it stopped.
ALTER TABLE rounds ADD COLUMN paused_ms INTEGER NOT NULL DEFAULT 0 CHECK (paused_ms >= 0);

-- When the round's deadline passed with nobody having acted: no DM turn started (an unattended adventure must not write turn after turn),
-- and the host was told once with a turn_deadline_passed feed event. The round's first action then starts its DM turn at once.
ALTER TABLE rounds ADD COLUMN deadline_passed_at TEXT;

-- Adventures paused before this migration stand still from now on.
UPDATE adventures SET paused_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') WHERE state = 'paused';
