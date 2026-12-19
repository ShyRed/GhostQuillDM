# The adventure feed is its own append-only stream, separate from the event log, replayed by event id

Everything the host and players see happen in an adventure reaches the browser as **feed events** on one SSE stream per adventure (`GET /api/adventures/{id}/events`, ADR-0008). Each persisted feed event is a row in `feed_events` with an increasing id, an event name and a self-contained JSON payload that is never changed afterwards. That id is the SSE event id, so a reconnecting `EventSource` sends it back as `Last-Event-ID` and gets every persisted event after it with one range query.

The feed is not the event log of rounds (ADR-0001). OOC chat lives only in the feed, and the DM's prompts are built from the event log tables only, never from `feed_events`, so the DM cannot see OOC chat (spec §5). When later tickets store an action or a DM turn, the command writes the event log row and also appends a feed event carrying what the browser needs; corrections (an edited or regenerated DM turn) are new feed events, never updates of old ones.

We chose this over one table that is both event log and feed, because the event log needs structure the turn engine queries (rounds, actions per player, edit windows, finality), while the feed needs only "everything after id N, in order". Copying a DM turn's text into a feed event costs some storage; small self-hosted groups can afford it, and in return replay never joins or re-renders anything and cannot show a different text than was streamed at the time.

## Rules for producers (later tickets follow these)

- Append feed events only inside the adventure's command (ADR-0010), after the change is committed, then publish them to the open streams. Ids then reach every stream in order.
- **Persisted** events carry an `id:`. **Live-only** events carry none, so a client's Last-Event-ID always names a persisted event: keep-alive `ping` events, and the token deltas of a DM turn that is still streaming.
- A client that connects while a DM turn streams gets the replay first, then one live-only snapshot of the turn's text so far, then the remaining deltas. To leave no gap, the hub takes the snapshot and registers the stream in one step. The finished turn arrives as a persisted event with the full text, which replaces whatever was streamed. A turn that fails leaves no persisted text (spec §5).
- Payloads are self-contained: names as they were at the time (e.g. the OOC author's username), no references the browser has to resolve.

## Consequences

- A stream that falls too far behind, or misses events for any other reason, is simply ended. The client reconnects and replays from the database, so the in-memory fan-out never needs to be reliable.
- A stream checks on every keep-alive (default every 15 s, `GhostQuill:FeedKeepAlive`) that the session is still valid and the user still the host or a player, and ends if not. A user who is taken out of an adventure, locked or deleted therefore stops receiving events within one keep-alive, and their reconnect gets 404 or 401. Deleting an adventure ends its streams at once.
- Without a cursor the whole feed replays. Once stories grow long (#8 onwards), the feed screen should load older history by paging and open the stream with `?after=`.
