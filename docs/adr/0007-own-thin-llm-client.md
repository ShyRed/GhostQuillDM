# Our own thin OpenAI-compatible client instead of an SDK

LLM access goes through a small in-house client (`HttpClient` + the built-in `SseParser` + source-generated JSON) behind our own interface, offering exactly: streamed chat, JSON-schema chat with the fallback chain, and embeddings.

The official OpenAI SDK and Microsoft.Extensions.AI are AOT-compatible, but local servers misbehave in ways we must handle ourselves (llama.cpp reports errors inside an HTTP 200 stream; servers differ in structured-output and `usage` support). We need exact `usage` numbers to calibrate token estimates. Owning ~200 lines is cheaper than working around an abstraction, and it keeps the binary and dependency list small.

## Consequences

- Request bodies are sent buffered with `Content-Length`; the walking skeleton found that chunked request bodies are rejected by simple servers.
