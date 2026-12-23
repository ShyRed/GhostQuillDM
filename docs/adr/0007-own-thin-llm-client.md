# Our own thin OpenAI-compatible client instead of an SDK

LLM access goes through a small in-house client (`HttpClient` + the built-in `SseParser` + source-generated JSON) behind our own interface, offering exactly: streamed chat, JSON-schema chat with the fallback chain, and embeddings.

The official OpenAI SDK and Microsoft.Extensions.AI are AOT-compatible, but local servers misbehave in ways we must handle ourselves (llama.cpp reports errors inside an HTTP 200 stream; servers differ in structured-output and `usage` support). We need exact `usage` numbers to calibrate token estimates. Owning ~200 lines is cheaper than working around an abstraction, and it keeps the binary and dependency list small.

## Consequences

- Request bodies are sent buffered with `Content-Length`; the walking skeleton found that chunked request bodies are rejected by simple servers.
- The JSON-schema chat is not streamed: a JSON reply is of no use until it is complete. Its fallback chain, schema check and mode memory live in `LlmGateway` ([ADR-0020](0020-call-log-stores-full-prompts-and-json-chat-remembers-its-mode.md)).
- Local servers report errors in three shapes (an OpenAI error object, a bare string, an engine error nested in a string), sometimes in an HTTP 200 body or stream (research: [local-llm-servers.md](../research/local-llm-servers.md) §4); the client reads all of them and names a context overflow `context_overflow`.
- Every LLM call opens a connection of its own (#78). .NET keeps the connection of an HTTP/1.0 answer for the next call although the server closes it ([dotnet/runtime#139164](https://github.com/dotnet/runtime/issues/139164)), and a POST sent into a closing connection fails as `connection_failed (ResponseEnded)` without a second try. The price is one TCP connect per call, and a TLS handshake for a remote provider.
