# A round is "player actions → DM turn", so memory work happens while players write

A **round** is defined as the players' actions followed by the DM turn that resolves them; the opening narration is round 0. When a DM turn becomes final (its edit window closes as the first action of the next round arrives), the Archivist processes the completed round in the background while the other players are still writing. The next DM call waits for the Archivist only if it is somehow still running.

The intuitive definition ("DM narrates, then players act") would put the Archivist directly between the last action and the next DM turn, making every player wait for memory work.

## Consequences

- "Only if it is somehow still running" is bounded (#17, [ADR-0021](0021-archivist-memory-rows-thread-history-and-rebuild.md)): a DM turn waits for the adventure's running Archivist pass at most `GhostQuill:ArchivistWaitTimeout` (default 60 s), then stops it and goes ahead; the pass is set aside without counting as a try and runs again after the turn is stored. The wait applies while the DM prompt reads memory (`GhostQuill:DmTurnReadsMemory`, on by default since #19); with it off a turn never waits: a pass gives way to a DM turn being written, and a pass whose call is already running when the turn starts is stopped by it and runs again after the turn, without counting as a try.
- In solo play there are no other players to write meanwhile: the action that makes a round final also starts the next turn, so the pass and the turn always meet. Giving way keeps the turn first; with the wait on, the turn pays for memory with up to the wait's bound.
