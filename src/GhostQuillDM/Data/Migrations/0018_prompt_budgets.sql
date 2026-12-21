-- Prompt assembly with budgets and token calibration (#19, docs/spec.md §6 and §7, ADR-0024).

-- The utility model's own context size (tokens). Condensing actions, extracting broken mechanical tags and the Archivist run on the utility
-- model and size their prompts by it; NULL means the provider's context size (the narration model's) holds for it too.
ALTER TABLE providers ADD COLUMN utility_context_size INTEGER CHECK (utility_context_size IS NULL OR utility_context_size >= 1024);

-- Characters per token, calibrated from the call log's usage (ADR-0024): per provider, model and adventure language, a smoothed estimate of
-- the prompt's code points per prompt token (the chat template's overhead per message taken off), and of the reply's code points per
-- completion token without the reasoning tokens. Updated after each successful DM or Archivist call that reported its usage; clamped to
-- sane bounds. Deleting the provider deletes its calibration (a provider that later gets its id starts from the seeds).
CREATE TABLE token_calibrations (
    provider_id      INTEGER NOT NULL REFERENCES providers(id) ON DELETE CASCADE,
    model            TEXT    NOT NULL,
    language         TEXT    NOT NULL CHECK (language IN ('en', 'de')),
    prompt_ratio     REAL    NOT NULL CHECK (prompt_ratio > 0),
    prompt_samples   INTEGER NOT NULL DEFAULT 0 CHECK (prompt_samples >= 0),
    output_ratio     REAL    CHECK (output_ratio IS NULL OR output_ratio > 0),
    output_samples   INTEGER NOT NULL DEFAULT 0 CHECK (output_samples >= 0),
    updated_at       TEXT    NOT NULL,
    PRIMARY KEY (provider_id, model, language)
);

-- The verbatim window of a DM turn's prompt (ADR-0024): the oldest round its prompt showed verbatim (rounds before it as their round summaries),
-- written with the attempt while it is pending, so dm_turns_verbatim needs no widening. The next turn starts from the newest of them and only
-- moves it on, by half of the verbatim rounds at once when they no longer fit, so the prompt's prefix stays the same for several rounds.
-- NULL: the attempt read no memory (written before #19, an edit, the opening, or memory switched off).
ALTER TABLE dm_turns ADD COLUMN verbatim_from INTEGER CHECK (verbatim_from IS NULL OR verbatim_from >= 0);
