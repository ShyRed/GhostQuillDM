# One server process; each adventure's changes go through a serialized queue

GhostQuillDM runs as a single instance (no clustering, no shared cache). Every state change of an adventure (submitting an action, the deadline firing, triggering or finishing a DM turn, a turn becoming final, applying Archivist output) is a command handled one at a time by that adventure's in-process queue. LLM calls go through a per-provider job queue with a configurable concurrency limit; DM turns take priority over background work.

The target is small self-hosted groups, so horizontal scaling is not worth the cost of distributed locking. Serializing per adventure removes races such as "two players submit as the deadline fires" without database-level locking.
