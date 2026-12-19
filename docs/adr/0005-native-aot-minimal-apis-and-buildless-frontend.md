# Native AOT: Minimal APIs and a plain, build-free web frontend

The server is a Native AOT, fully trimmed executable on .NET 11. That rules out MVC, Razor Pages, Blazor, ASP.NET Core Identity and EF Core (whose AOT support is "highly experimental"). The server is Minimal APIs with System.Text.Json source generation. The UI is plain HTML, CSS and ES modules (web components only where they help, no SPA framework and no Node build step), embedded in the executable and served through `ManifestEmbeddedFileProvider`.

We rejected server-rendered HTML (needs a source-generated template library under AOT) and a SPA with a build step (adds a Node toolchain to an otherwise single-binary project). See `docs/research/aot-stack.md`.

## Consequences

- CI publishes with AOT and treats every trim/AOT warning (IL2xxx/IL3xxx) as an error.
- No reflection-based libraries; every dependency must be AOT-compatible.
- "Single file" in v1 means the executable plus the native SQLite library; static linking is deferred.
- Native AOT cannot cross-compile between operating systems, so each platform is built on its own OS.
