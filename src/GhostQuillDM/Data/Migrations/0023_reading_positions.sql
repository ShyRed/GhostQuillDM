-- The reading position (#146, docs/spec.md §8, ADR-0032): how far each user has read in an adventure, on whatever device, and what they skipped on the
-- way. It is theirs alone: no answer to anybody else and no export has it.

-- round: the newest round read, that is, whose DM turn's end was on their screen. attempt: the version of that DM turn they saw; when the round's DM
-- turn is a newer one, they have not read the round as it is now. The pair only ever grows. No row: nothing is known, as for everybody before this
-- migration. Not in adventure_players, because the host reads too and is a player only with a character. AdventureStore.RemovePlayerAsync deletes
-- the row of who leaves or is kicked.
-- gap_first, gap_last: the rounds before the position they still have to catch up on, NULL without any. Its start only moves forward.
CREATE TABLE reading_positions (
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    round        INTEGER NOT NULL CHECK (round >= 0),
    attempt      INTEGER NOT NULL CHECK (attempt >= 1),
    gap_first    INTEGER CHECK (gap_first >= 0),
    gap_last     INTEGER,
    PRIMARY KEY (adventure_id, user_id),
    CHECK ((gap_first IS NULL) = (gap_last IS NULL)),
    CHECK (gap_first <= gap_last AND gap_last < round)
);
CREATE INDEX reading_positions_user ON reading_positions (user_id);
