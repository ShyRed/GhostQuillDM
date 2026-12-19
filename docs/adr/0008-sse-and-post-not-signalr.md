# Server-Sent Events plus POST requests for real-time play, not SignalR

Server-to-browser updates (streamed DM turns, phase changes, OOC chat, notifications) use Server-Sent Events (`TypedResults.ServerSentEvents`); everything from the browser is a plain JSON POST. The browser's `EventSource` reconnects on its own and sends `Last-Event-ID`, which we answer by replaying from the event log.

SignalR works under AOT only with the JSON protocol and without strongly typed hubs, and turn-based play needs no client-to-server streaming. Revisit only if typing indicators or presence become requirements.
