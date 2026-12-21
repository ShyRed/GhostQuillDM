-- Prompt assembly with budgets and token calibration (#19, docs/spec.md §6 and §7, ADR-0025).

-- The utility model's own context size (tokens). Condensing actions, extracting broken mechanical tags and the Archivist run on the utility
-- model and size their prompts by it; NULL means the provider's context size (the narration model's) holds for it too.
ALTER TABLE providers ADD COLUMN utility_context_size INTEGER CHECK (utility_context_size IS NULL OR utility_context_size >= 1024);

-- Characters per token, calibrated from the call log's usage (ADR-0025): per provider, model and adventure language, a smoothed estimate of
-- the prompt's code points per prompt token (the chat template's overhead per message taken off), and of the reply's code points per
-- completion token without the reasoning tokens. Updated after each successful DM or Archivist call that reported its usage; a sample, and the
-- estimate, stay within 0.6 to 1.6 times the language's seed. prompt_samples 0: no prompt measured yet (the seed applies). overflows: how often
-- the server refused a prompt as too long for its context since the key was created; the first resets the estimate to the seed, a later one
-- also takes the safety margin off the seed. Deleting the provider deletes its calibration (a provider that later gets its id starts from the
-- seeds).
CREATE TABLE token_calibrations (
    provider_id      INTEGER NOT NULL REFERENCES providers(id) ON DELETE CASCADE,
    model            TEXT    NOT NULL,
    language         TEXT    NOT NULL CHECK (language IN ('en', 'de')),
    prompt_ratio     REAL    NOT NULL CHECK (prompt_ratio > 0),
    prompt_samples   INTEGER NOT NULL DEFAULT 0 CHECK (prompt_samples >= 0),
    output_ratio     REAL    CHECK (output_ratio IS NULL OR output_ratio > 0),
    output_samples   INTEGER NOT NULL DEFAULT 0 CHECK (output_samples >= 0),
    overflows        INTEGER NOT NULL DEFAULT 0 CHECK (overflows >= 0),
    updated_at       TEXT    NOT NULL,
    PRIMARY KEY (provider_id, model, language)
);

-- The verbatim window of a DM turn's prompt (ADR-0025): the oldest round its prompt showed verbatim, and the oldest round whose summary its
-- compacted rounds showed (summaries from there up to the window). Written with the attempt while it is pending, so dm_turns_verbatim needs no
-- widening. The next turn starts from the newest of each and only moves them on, at once and by enough to stay put for several rounds, so the
-- prompt's prefix stays the same between compactions. NULL: the attempt read no memory (written before #19, an edit, the opening, or memory
-- switched off).
ALTER TABLE dm_turns ADD COLUMN verbatim_from INTEGER CHECK (verbatim_from IS NULL OR verbatim_from >= 0);
ALTER TABLE dm_turns ADD COLUMN summaries_from INTEGER CHECK (summaries_from IS NULL OR summaries_from >= 0);

-- A version per adventure that every change to its entity cards bumps (a card, a value, a note, a character link), so the DM turn's card index
-- (its alias automaton) knows when to build again. Kept by triggers, so no write path can forget it; not bumped while the adventure itself is
-- being deleted.
CREATE TABLE card_versions (
    adventure_id INTEGER PRIMARY KEY REFERENCES adventures(id) ON DELETE CASCADE,
    version      INTEGER NOT NULL
);

CREATE TRIGGER entity_cards_version_insert AFTER INSERT ON entity_cards
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = NEW.adventure_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) VALUES (NEW.adventure_id, 1)
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER entity_cards_version_update AFTER UPDATE ON entity_cards
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = NEW.adventure_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) VALUES (NEW.adventure_id, 1)
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER entity_cards_version_delete AFTER DELETE ON entity_cards
WHEN EXISTS (SELECT 1 FROM adventures WHERE id = OLD.adventure_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) VALUES (OLD.adventure_id, 1)
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER card_values_version_insert AFTER INSERT ON card_values
WHEN EXISTS (SELECT 1 FROM entity_cards e JOIN adventures a ON a.id = e.adventure_id WHERE e.id = NEW.card_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) SELECT adventure_id, 1 FROM entity_cards WHERE id = NEW.card_id
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER card_values_version_delete AFTER DELETE ON card_values
WHEN EXISTS (SELECT 1 FROM entity_cards e JOIN adventures a ON a.id = e.adventure_id WHERE e.id = OLD.card_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) SELECT adventure_id, 1 FROM entity_cards WHERE id = OLD.card_id
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER card_notes_version_insert AFTER INSERT ON card_notes
WHEN EXISTS (SELECT 1 FROM entity_cards e JOIN adventures a ON a.id = e.adventure_id WHERE e.id = NEW.card_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) SELECT adventure_id, 1 FROM entity_cards WHERE id = NEW.card_id
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;

CREATE TRIGGER card_notes_version_delete AFTER DELETE ON card_notes
WHEN EXISTS (SELECT 1 FROM entity_cards e JOIN adventures a ON a.id = e.adventure_id WHERE e.id = OLD.card_id)
BEGIN
    INSERT INTO card_versions (adventure_id, version) SELECT adventure_id, 1 FROM entity_cards WHERE id = OLD.card_id
    ON CONFLICT (adventure_id) DO UPDATE SET version = version + 1;
END;
