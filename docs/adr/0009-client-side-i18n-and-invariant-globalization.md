# UI translations live in the browser; the server stays culture-invariant

UI strings are client-side JSON dictionaries (`de.json`, `en.json`); the API returns error *codes*, not messages; dates and numbers are formatted by the browser. The server's only language-specific content is the DM prompt templates, kept as one complete template set per adventure language (instructions in the same language as the narration, because small models drift back to English when instructed in English).

This lets the server keep `InvariantGlobalization=true`: no libicu dependency on Linux and a smaller binary. Server-side `.resx` localization would force invariant mode off.

## Consequences

- Case-insensitive matching of German names under invariant mode was verified in the native binary (`--self-check`, run in CI). Entity alias matching must use ordinal ignore-case comparisons, not culture-aware ones. These do not treat `ß` and `SS` as equal ("Straße" vs "STRASSE"), so aliases should list both spellings when it matters. The entity cards' alias trigger (`AliasMatcher`, [ADR-0023](0023-entity-cards-as-value-history-with-alias-triggers.md)) does so, and `--self-check` checks it on the native binary.
- Adding a language means a UI dictionary plus a full prompt template set.
