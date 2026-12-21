-- Optional embeddings for retrieval (#24, docs/spec.md §6 and §7, ADR-0011, ADR-0029).

-- A provider's optional embeddings endpoint: a model (NULL: none, and retrieval stays full-text only), the dimension its vectors must have, the
-- prefix scheme (none, or nomic's "search_document: " / "search_query: "), and a base URL of its own (NULL: the provider's base URL; llama.cpp
-- needs a server instance of its own for embeddings). Its API key is encrypted with Data Protection like the chat key; without one, the
-- provider's key is sent to the provider's own origin only, never to another server.
ALTER TABLE providers ADD COLUMN embedding_base_url TEXT;
ALTER TABLE providers ADD COLUMN embedding_api_key_protected TEXT;
ALTER TABLE providers ADD COLUMN embedding_model TEXT;
ALTER TABLE providers ADD COLUMN embedding_dimension INTEGER CHECK (embedding_dimension IS NULL OR embedding_dimension BETWEEN 1 AND 8192);
ALTER TABLE providers ADD COLUMN embedding_prefix TEXT NOT NULL DEFAULT 'none' CHECK (embedding_prefix IN ('none', 'nomic'));
-- Bumped by every save of the provider: a call made before the save neither backs the provider off nor marks a memory as failing.
ALTER TABLE providers ADD COLUMN embedding_version INTEGER NOT NULL DEFAULT 0;

-- A memory's vector: L2-normalised float32, little-endian, made by the provider, model, dimension and prefix scheme it names. Retrieval compares
-- only the vectors of the adventure's current provider's model, dimension and scheme, so a change of any of them invalidates the vectors before
-- it (saving the provider also deletes them), and the memories are embedded again in the background. One vector per memory; it goes with its
-- memory (a rebuild drops the memories of its rounds), its adventure and its provider.
CREATE TABLE memory_vectors (
    memory_id    INTEGER PRIMARY KEY REFERENCES memories(id) ON DELETE CASCADE,
    adventure_id INTEGER NOT NULL REFERENCES adventures(id) ON DELETE CASCADE,
    provider_id  INTEGER NOT NULL REFERENCES providers(id) ON DELETE CASCADE,
    model        TEXT    NOT NULL,
    dimension    INTEGER NOT NULL CHECK (dimension BETWEEN 1 AND 8192),
    prefix       TEXT    NOT NULL CHECK (prefix IN ('none', 'nomic')),
    vector       BLOB    NOT NULL CHECK (length(vector) = 4 * dimension)
);
CREATE INDEX memory_vectors_adventure ON memory_vectors (adventure_id, provider_id, model, dimension, prefix);
CREATE INDEX memory_vectors_provider ON memory_vectors (provider_id);

-- A memory whose own embedding failed (a server refusing that one input, e.g. llama.cpp's "input is too large to process", or a vector of
-- zeros): the background embedding skips it until next_try_at, waiting twice as long after each failure, so one memory never holds up the
-- others or its provider. Kept per key and provider version: a vector made later, a new key, a save of the provider (it may have fixed the
-- cause) or the memory's end makes it moot.
CREATE TABLE memory_vector_failures (
    memory_id    INTEGER PRIMARY KEY REFERENCES memories(id) ON DELETE CASCADE,
    provider_id  INTEGER NOT NULL REFERENCES providers(id) ON DELETE CASCADE,
    model        TEXT    NOT NULL,
    dimension    INTEGER NOT NULL,
    prefix       TEXT    NOT NULL,
    version      INTEGER NOT NULL,
    attempts     INTEGER NOT NULL CHECK (attempts >= 1),
    error        TEXT    NOT NULL,
    next_try_at  TEXT    NOT NULL
);
