# Retrieval works without embeddings; vectors are optional and brute-force

Memory retrieval is based on entity name/alias triggers and SQLite FTS5 (diacritics folding, prefix indexes, plus a trigram table for German compound words). If the admin configures an embeddings endpoint, a multilingual semantic score is added, computed by brute-force cosine similarity in C# over vectors stored as BLOBs.

Many local setups have no embeddings endpoint (llama.cpp needs a second server instance for it), so it cannot be required. sqlite-vec is pre-1.0 with no .NET package and would mean shipping a native extension per platform; brute force is fast enough at our scale (one adventure's memories). Revisit only if measurements say so.

Since #20, [ADR-0026](0026-memory-retrieval-by-fts5-and-a-scored-greedy-fill.md) says how the index is kept, queried and scored; the embeddings come in through its `ISemanticRelevance` seam. Since #24, [ADR-0029](0029-optional-embeddings-add-a-weighted-cosine-from-vectors-made-in-the-background.md) says how: the endpoint and its key, vectors keyed by provider, model, dimension and prefix scheme, embedded in the background, and a cosine added with its own weight. The measured embedding model (nomic-embed-text-v1.5) is weak in German, so it is not the "multilingual semantic score" assumed above unless the admin picks a multilingual model; full-text search stays primary.
The FTS5 index is per adventure rather than one shared index, as measured and decided in [ADR-0028](0028-memory-index-tables-per-adventure-created-by-the-server.md).
