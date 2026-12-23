# The adventure feed is its own append-only stream, separate from the event log, replayed by event id

Everything the host and players see happen in an adventure reaches the browser as **feed events** on one SSE stream per adventure (`GET /api/adventures/{id}/events`, ADR-0008). Each persisted feed event is a row in `feed_events` with:
- an increasing id;
- an event name;
- a self-contained JSON payload that is never changed afterwards;
- optionally the key of the live text it finishes.

That id is the SSE event id. A reconnecting `EventSource` sends it back as `Last-Event-ID` and gets every persisted event after it with one range query.

The feed is not the event log of rounds (ADR-0001). OOC chat lives only in the feed. The DM's prompts are built from the event log tables only, never from `feed_events`, so the DM cannot see OOC chat (spec §5). When later tickets store an action or a DM turn, the command writes the event log row and also appends a feed event carrying what the browser needs. Corrections (an edited or regenerated DM turn) are new feed events, never updates of old ones.

We chose this over one table that is both event log and feed. The event log needs structure the turn engine queries: rounds, actions per player, edit windows, finality. The feed needs only "everything after id N, in order". Copying a DM turn's text into a feed event costs some storage, which small self-hosted groups can afford. In return, replay never joins or re-renders anything, and cannot show a different text than was streamed at the time.

## Persisted and live-only events

- **Persisted** events have an id above 0 and carry an SSE `id:`.
- **Live-only** events have no id, so a client's Last-Event-ID always names a persisted event. They are:
  - the keep-alive `ping`;
  - the `reset` notice (below);
  - the snapshot and deltas of a **live text**: text still being produced, such as a streaming DM turn.
- A live text has a key, e.g. `turn:42`:
  - `FeedHub.StartLive` starts it, with a function that turns the text so far into a snapshot event.
  - `FeedHub.AppendLive` adds text and sends its delta in one step.
  - The persisted event with the finished text names the key in `live_key` and ends the live text when it is published.
  - `StartLive` returns a handle. Disposing it ends the live text unless the final event already did, so a producer that fails or is cancelled leaves nothing behind (`using`). A failed turn's partial text is discarded this way (spec §5); `FeedHub.EndLive` does the same by key.
  - A live text with no new text for 10 minutes is dropped anyway. A producer therefore calls `StartLive` when the first text arrives, not when the turn is queued (an LLM job may wait in its provider's queue for longer). `StartLive` for a deleted adventure does nothing.

## Rules for producers (later tickets follow these)

- **Append in the command's transaction, publish after the commit:**
  - Use `FeedStore.AppendAsync(connection, transaction, …)` inside the adventure's command (ADR-0010), so the event log row and its feed event commit together.
  - Then call `FeedHub.Publish` after the commit, still inside the command. Ids then reach every stream in order.
- **A fresh live key for every streamed attempt**, e.g. `turn:42:1`, then `turn:42:2` for a regenerate. Streams (and clients) skip live events of a key whose final event they already have, so a reused key would hide the regenerated stream.
- **Delta and snapshot payloads carry the turn they belong to**, and so does the finished event's payload. The client replaces that turn's text with the final one, and ignores live events of a key it already has in final form.
- **Snapshot functions stay trivial** (format the text): they run under the hub's lock. A throwing one fails only the subscription that asked for it.
- **Background work from a command** (e.g. streaming the turn) starts with `AdventureCommandQueue.StartBackground`, so it may queue a command (store the turn, mark it failed) at any time; that command then waits its turn.
- **Coalesce deltas** (about every 100 ms rather than per token).
- Payloads are self-contained: names as they were at the time (e.g. the OOC author's username), and no references the browser has to resolve.

## Rules for the stream

1. Subscribe to the hub. This queues a snapshot of every live text in progress, and from then on the subscription receives every new event.
2. Check access again (a delete may have run in between), and send a `ping` so the response starts.
3. If the cursor lies beyond every id this database ever handed out (`sqlite_sequence`), send `reset` and replay from 0. This happens when the database was restored or replaced while a tab stayed open; the client then drops what it shows.
4. Replay the persisted events after the cursor from the database, in pages, and note the live texts their events finish.
5. Then go live:
   - Persisted events at or below the last id sent are skipped, so nothing is doubled.
   - Live events of a live text already finished are skipped. This covers a turn that finished during the replay, whose stale snapshot and deltas still sit in the subscription.
   - Other live events pass.
6. Every keep-alive interval (default 15 s, `GhostQuill:FeedKeepAlive`), on a fixed schedule however busy the adventure is and however slowly the client reads, the stream checks that the session is still valid and the user still the host or a player. The check runs before the next event goes out. If it fails, the stream ends. A `ping` goes out only if nothing else did in that interval.

## Consequences

- **Falling behind:**
  - A stream that falls more than 256 persisted events behind is ended, and its client reconnects and replays from the database.
  - Live-only events are counted separately (limit 2048), so a long streaming turn does not cut off a slow phone. A stream ended for live events gets a fresh snapshot when it reconnects.
  - The in-memory fan-out therefore never needs to be reliable.
- **Losing access:** a user who loses access to an adventure (e.g. is locked) stops receiving events within one keep-alive interval, and their reconnect gets 404 or 401. Deleting an adventure ends its streams at once, and so (since #14, ADR-0022) does a player leaving, being kicked or being deleted: their streams end in the same command, a replay still under way included.
- **Limits:** one user may hold at most `GhostQuill:MaxStreamsPerUser` streams (default 8; more get 429 `too_many_streams`, and the panel says so while it retries), and post at most `GhostQuill:OocMessagesPerMinute` OOC messages (default 30).
  - The OOC limit is a fixed window: around a window boundary a user can post up to twice the limit in a short burst. That is acceptable for small groups.
  - A connection that dies silently (a phone losing its network without closing the connection) keeps its stream slot until a write to it fails, which TCP can take minutes to notice. Over plain HTTP/1.1 a browser allows only 6 connections per server, so every open feed tab takes one of them. Behind an HTTP/2 reverse proxy this limit does not apply.
- **Restored databases:** the `reset` notice only catches a database whose highest id is below the client's cursor. A restored database that has since handed out ids beyond the cursor mixes the two histories in that tab until it reloads. An instance id in the stream would catch this, if it ever matters.
- **Replay without a cursor:** the whole feed replays. For long stories the server also answers with parts of the feed: the story by rounds and the OOC chat by pages, each with the id to open the stream with (`?after=`) ([ADR-0032](0032-the-story-is-read-in-slices-cut-from-the-feed-by-round-and-a-stream-goes-on-where-the-slice-ends.md)). The playing page opens with such a part (#102), so in the app the whole feed replays only for an adventure without any event yet, or for a moment after a `reset`, until the page has closed that stream and loaded the newest rounds again.
- **Shutdown:** shutdown ends every subscription at once. A stream that is in the middle of a long replay, or blocked writing to a client that does not read, notices only when that finishes. The host's shutdown timeout bounds this.
