# Server-Sent Events plus POST requests for real-time play, not SignalR

Server-to-browser updates (streamed DM turns, phase changes, OOC chat, notifications) use Server-Sent Events (`TypedResults.ServerSentEvents`); everything from the browser is a plain JSON POST. The browser's `EventSource` reconnects on its own and sends `Last-Event-ID`, which we answer by replaying the adventure feed from the database ([ADR-0013](0013-adventure-feed-separate-from-event-log.md)); the feed is kept apart from the event log of rounds.

SignalR works under AOT only with the JSON protocol and without strongly typed hubs, and turn-based play needs no client-to-server streaming. Revisit only if typing indicators or presence become requirements.
