# One server process; each adventure's changes go through a serialized queue

GhostQuillDM runs as a single instance (no clustering, no shared cache). Every state change of an adventure (submitting an action, the deadline firing, triggering or finishing a DM turn, a turn becoming final, applying Archivist output) is a command handled one at a time by that adventure's in-process queue. LLM calls go through a per-provider job queue with a configurable concurrency limit; DM turns take priority over background work.

The target is small self-hosted groups, so horizontal scaling is not worth the cost of distributed locking. Serializing per adventure removes races such as "two players submit as the deadline fires" without database-level locking.

## Consequences

- The queue is `AdventureCommandQueue`: `RunAsync(adventureId, command, ct)`. Commands of one adventure run one at a time in arrival order; the caller's token cancels only the wait, and a started command runs to the end. A command re-checks the user's role and the adventure's state inside itself, because a command queued earlier (a delete, a kick) may have changed them.
- Commands are short: a few statements in one SQLite transaction. Slow work, above all LLM calls, runs outside the queue and hands its result to a later command (for example "start the DM turn", stream outside, then "store the finished turn"). Otherwise one slow turn would block every OOC message and action of its adventure.
- A command must not wait for another command of its own adventure; that waits forever.
- **Delete**: deleting an adventure is itself a command. Commands queued behind it find the adventure gone (404), its open streams end, and the queue keeps no per-adventure state once a lane is empty.
- **Shutdown**: the queue holds nothing durable. During a graceful shutdown the requests in flight finish, with their commands; a process that dies mid-command loses nothing committed, because each command is one transaction. Open adventure streams are ended when shutdown starts and reconnect with Last-Event-ID after the restart (ADR-0013). Commands that later tickets start on timers (deadlines, Archivist output) must be re-derivable from the database at startup.
- Changes that are about a user rather than an adventure (deleting or locking a user) do not run through the adventure queues. Commands must therefore not assume the player list is unchanged since the previous command.
