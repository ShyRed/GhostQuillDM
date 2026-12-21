-- Chapters and the synopsis (#21, docs/spec.md §6, ADR-0027): the middle and top of the memory's hierarchy, round summaries → chapter summaries →
-- synopsis, each level rebuilt from its children (ADR-0001). The "chapters" turn-final hook closes a chapter when its last round is archived,
-- through the outbox (turn_final_jobs), on the utility model. Everything here but the host's chapter ends is derived from the event log and is
-- dropped and derived again by a rebuild (MemoryStore.RebuildAsync), except what the host pinned (#22 writes it; the flag exists now). Times are
-- ISO 8601 in UTC.

-- A closed chapter: rounds first_round to last_round of the adventure, contiguous with the chapter before it (chapter 1 starts at round 0). Its
-- number is its position. closed_by says why it closed: the Archivist marked its last round as ending a scene ('scene'), it reached the server's
-- chapter fallback or the next chapter, a pinned one, begins after it ('fallback'), or the host ended it ('host'). summary is built from its
-- rounds' summaries (rounds_summarized of them; '' when none of its rounds had one, so there was nothing to summarize). A pinned chapter is the
-- host's: a rebuild keeps it, rounds and summary.
CREATE TABLE chapters (
    id                INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id      INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    first_round       INTEGER NOT NULL CHECK (first_round >= 0),
    last_round        INTEGER NOT NULL CHECK (last_round >= first_round),
    closed_by         TEXT    NOT NULL CHECK (closed_by IN ('scene', 'fallback', 'host')),
    summary           TEXT    NOT NULL,
    rounds_summarized INTEGER NOT NULL CHECK (rounds_summarized >= 0),
    pinned            INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1)),
    closed_at         TEXT    NOT NULL,
    UNIQUE (adventure_id, first_round)
);
CREATE INDEX chapters_adventure ON chapters (adventure_id, last_round);

-- Chapters never overlap, end with a final round, and keep their rounds (only a rebuild drops one, then closes it again).
CREATE TRIGGER chapters_apart BEFORE INSERT ON chapters
WHEN EXISTS (SELECT 1 FROM chapters c WHERE c.adventure_id = NEW.adventure_id AND c.first_round <= NEW.last_round AND c.last_round >= NEW.first_round)
BEGIN
    SELECT RAISE(ABORT, 'chapters do not overlap');
END;

CREATE TRIGGER chapters_of_final_rounds BEFORE INSERT ON chapters
WHEN NOT EXISTS (SELECT 1 FROM rounds r WHERE r.adventure_id = NEW.adventure_id AND r.number = NEW.last_round AND r.final_dm_turn_id IS NOT NULL)
BEGIN
    SELECT RAISE(ABORT, 'a chapter ends with a final round');
END;

CREATE TRIGGER chapters_rounds_fixed BEFORE UPDATE OF adventure_id, first_round, last_round, closed_by ON chapters
BEGIN
    SELECT RAISE(ABORT, 'a chapter keeps its rounds');
END;

-- The synopsis's history: one row per refresh, never edited. The current synopsis is the newest row. through_round is the last round of the
-- newest chapter it was built from, chapters how many chapter summaries it covers. A pinned synopsis is the host's: refreshes leave it the current
-- one, and a rebuild keeps it.
CREATE TABLE synopses (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    adventure_id  INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    through_round INTEGER NOT NULL CHECK (through_round >= 0),
    chapters      INTEGER NOT NULL CHECK (chapters >= 1),
    text          TEXT    NOT NULL CHECK (text <> ''),
    pinned        INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1)),
    created_at    TEXT    NOT NULL
);
CREATE INDEX synopses_adventure ON synopses (adventure_id, id);

CREATE TRIGGER synopses_verbatim BEFORE UPDATE OF adventure_id, through_round, chapters, text ON synopses
BEGIN
    SELECT RAISE(ABORT, 'a synopsis keeps its history');
END;

-- The host's "end chapter": the chapter closes with round `round`, the next round of the adventure to become final when the host asked (so the
-- turn they had just read, if it was still in its edit window). Host input, not derived: a rebuild keeps it and closes the chapter there again.
CREATE TABLE chapter_ends (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    round        INTEGER NOT NULL CHECK (round >= 0),
    requested_at TEXT    NOT NULL,
    PRIMARY KEY (adventure_id, round)
);
