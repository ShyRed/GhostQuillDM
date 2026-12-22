-- What the secret guard withheld from a round's public memory (#68, docs/spec.md §6, ADR-0023): the texts it made DM-only, one per line (without
-- line breaks of their own), wherever they stand now: a fact, a card's note or a DM-only card. They repeat a secret but
-- say ordinary things too, so they are never guarded as secrets themselves. Empty for the rounds archived before, which no guard had read. The row
-- goes with its round in a rebuild and with its adventure.
ALTER TABLE round_archives ADD COLUMN withheld TEXT NOT NULL DEFAULT '';
