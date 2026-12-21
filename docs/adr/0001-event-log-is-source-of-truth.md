# The event log is the source of truth; all memory is derived

Every DM turn and action is stored verbatim and never deleted. (Since #14, ADR-0022: an action or roll whose round's DM turn has not started is not part of the event log yet; a player who leaves, is kicked or is deleted takes it along, and it is deleted unrevealed.) Round summaries, facts, entity cards, chapter summaries and the synopsis are *derived* from the event log and can be rebuilt from it. We chose this over memory as the primary store (MemGPT-style self-edited memory) because LLM summaries lose detail and drift (recursive book summaries matched human quality only ~5% of the time), and because regenerate/edit, host corrections, prompt improvements and model changes all need a way to recompute memory. See `docs/research/dm-memory.md`.

## Consequences

- Memory rows carry provenance (the round they came from) so they can be invalidated and rebuilt.
- Superseded entity values are kept with their round number rather than overwritten, so retcons and "what did we know at round N" stay possible.
- Pinned (host-edited) values survive a rebuild.
- "Never deleted" holds for the life of the adventure: deleting the whole adventure (by its host or an admin, spec §3) removes its event log with everything else, and nothing else does. Deleting a user removes only adventures they host alone; while others take part, the delete is refused (spec §2).
