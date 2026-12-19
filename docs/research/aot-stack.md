# Research: Native AOT stack for GhostQuillDM

Status: research notes, December 2026. Each claim links to its source in the Sources list at the end ([S1], [S2], ...). "Verified in source" means the attribute or flag was read directly from the upstream repo's `main` branch.

## TL;DR: recommended stack

| Concern | Choice | AOT status | Source |
| --- | --- | --- | --- |
| Runtime | **.NET 10 LTS** (`net10.0`), moving to .NET 12 LTS when it ships. .NET 11 STS is also fine. Both reach end of support on 14 Nov 2028 | n/a | [S1] |
| Web framework | Minimal APIs + `WebApplication.CreateSlimBuilder`, Request Delegate Generator (RDG) on automatically | Partial (Minimal APIs); MVC, Razor Pages and Blazor Server not supported | [S2][S3] |
| JSON | System.Text.Json source generation (`JsonSerializerContext`), plus `JsonSerializerIsReflectionEnabledByDefault=false` implied by AOT | Required | [S2] |
| Real-time | **Server-Sent Events** via `TypedResults.ServerSentEvents` + REST POSTs for actions. SignalR (JSON protocol) as the fallback | SSE: plain Minimal API result; SignalR: partial, with limits | [S4][S5] |
| Auth | Cookie authentication (`AddCookie`) + a custom user table; **not** ASP.NET Core Identity | Cookies: trimmable, no RUC (verified in source). Identity: `RequiresUnreferencedCode` | [S6][S7][S8] |
| Password hashing | `PasswordHasher<T>` from Microsoft.Extensions.Identity.Core, used on its own, `IterationCount` raised to >= 220,000 | Trimmable (verified in source), in shared framework | [S9][S10][S11] |
| CSRF | SameSite=Strict/Lax cookie + JSON-only endpoints + antiforgery for any form posts | Antiforgery trimmable (verified) | [S12][S13] |
| Static UI | Plain HTML/CSS/ES modules embedded with `ManifestEmbeddedFileProvider` + `UseStaticFiles` (true single file). `MapStaticAssets` only if files on disk are acceptable | StaticFiles supported | [S2][S14] |
| Localization | `IStringLocalizer` + .resx (en, de); **`InvariantGlobalization=false`** | Supported; satellites embedded by ILC | [S2][S15][S16] |
| Data access | **Microsoft.Data.Sqlite (ADO.NET) + Dapper.AOT**, or hand-written ADO.NET. Not EF Core | EF Core NativeAOT is "highly experimental" | [S17][S18][S19] |
| SQLite native | `SQLitePCLRaw.bundle_e_sqlite3` (pulled in by Microsoft.Data.Sqlite 11.x → SQLitePCLRaw 3.0.5) | Works; ships as a separate native lib unless statically linked | [S20][S21][S22] |
| Full-text search | SQLite FTS5 (compiled into e_sqlite3) | Yes | [S23] |
| Vector search | Start with BLOB embeddings + brute-force cosine in C#. sqlite-vec is optional and loaded as a native extension | sqlite-vec is pre-v1, no official NuGet | [S24][S25] |
| LLM client | **Microsoft.Extensions.AI `IChatClient`** + `Microsoft.Extensions.AI.OpenAI` (official `OpenAI` SDK with custom `Endpoint`). A hand-rolled `IChatClient` over `HttpClient` + `SseParser` stays available as an escape hatch | Both packages `IsAotCompatible=true` (verified) | [S26][S27][S28][S29] |
| Tests | xUnit + `WebApplicationFactory<Program>` (JIT) for most tests, plus a CI job that AOT-publishes and smoke-tests the binary | n/a | [S30][S31] |

## 1. ASP.NET Core under Native AOT

**Version.** .NET 11 shipped 10 Nov 2026 as an STS release. .NET 10 (Nov 2025) is the current LTS. The support policy page gives **both** an end-of-support date of 14 Nov 2028 [S1]. Pick .NET 10 for the most mature third-party AOT ecosystem, or .NET 11 for SignalR auth refresh, async validation and the automatic cross-origin CSRF check [S32]. Either way the next hop is .NET 12 LTS.

**Support matrix.** The official table [S2] (covers aspnetcore-10.0 through 12.0) lists:
- Supported: CORS, gRPC, HealthChecks, HttpLogging, JWT authentication, Localization, OutputCaching, RateLimiting, ResponseCompression, Rewrite, StaticFiles, WebSockets.
- Partial: Minimal APIs, SignalR.
- Not supported: Blazor Server, MVC, OData, Session, SPA, and "Other Authentication".

The `webapiaot` template uses `CreateSlimBuilder`. That builder leaves out HTTPS endpoint config, HTTP/3, IIS integration, `UseStaticWebAssets`, and regex/alpha route constraints. You can add HTTPS back with `UseKestrelHttpsConfiguration()` [S2].

- **Minimal APIs / RDG.** The RDG turns each `Map*` call into a source-generated request delegate. It is on automatically when `PublishAot` or trimming is enabled. Every body or return type has to be registered on a `JsonSerializerContext` inserted into `TypeInfoResolverChain` [S3]. ProblemDetails already has its own internal source-gen context (`ProblemDetailsJsonContext`), so `AddProblemDetails` is safe [S33]. .NET 10 also adds a source-generated `AddValidation()` for Minimal APIs [S4].
- **Razor Pages / MVC / Blazor.** None of these work. Razor Pages and Razor Components carry "does not currently support trimming or native AOT" warnings, and full Blazor AOT is a .NET 12 planning epic [S34]. So the UI must be static files plus JS.
- **SSE.** .NET 10 added `TypedResults.ServerSentEvents(IAsyncEnumerable<SseItem<T>>, eventType)` [S4]. In .NET 11 the generated OpenAPI describes these endpoints with `itemSchema`. Note: returning `IAsyncEnumerable<SseItem<T>>` directly serializes JSON, not SSE, so you must use `TypedResults.ServerSentEvents` [S32]. SSE uses the browser's native `EventSource`, which reconnects automatically and sends `Last-Event-ID`. That pairs well with an append-only turn log in SQLite for replay. It needs no JS library and has no hub limitations.
- **SignalR.** AOT support arrived in .NET 9 with these limits [S5]:
  - JSON protocol only, with STJ source generation.
  - No `IAsyncEnumerable<T>`/`ChannelReader<T>` parameters where T is a struct.
  - **Strongly typed hubs (`Hub<T>`) are not supported under PublishAot.**
  - Only `Task`/`ValueTask` async return types.

  MessagePack needs runtime-compiled expressions and won't work [S35]. SignalR is usable but brings a vendored `signalr.js`. Consider it only if bidirectional streaming or groups turn out to be needed.
- **WebSockets.** Supported [S2]. Raw WebSockets mean writing your own protocol, so SSE is simpler for server→client narration.
- **Cookie auth.** The matrix's "Other Authentication: not supported" row predates later work. `Microsoft.AspNetCore.Authentication.Cookies` is `<IsTrimmable>true</IsTrimmable>` and `AddCookie` has no `RequiresUnreferencedCode` (verified in source) [S6]. DataProtection, which cookie auth needs, was made trim-safe: XML-encryption paths carry `UnconditionalSuppressMessage`, see PR #48082 [S36][S37]. Issue #47410 still tracks separating DataProtection from `AddAuthentication` [S38]. Treat it as "works, not officially listed" and prove it in the first spike with warnings-as-errors. .NET 10 cookie auth returns 401/403 instead of redirecting for API endpoints (`IApiEndpointMetadata`), which suits a JS front end [S4].
- **ASP.NET Core Identity.** `AddIdentity` is annotated `[RequiresUnreferencedCode("Identity middleware does not currently support trimming or native AOT.")]` (verified in source) [S7]. It is also far heavier than "register → admin unlocks → login" needs. Skip it.
- **Antiforgery.** The package is trimmable (verified) [S12]. Since .NET 8, form-bound Minimal API parameters automatically require antiforgery validation [S13]. If all endpoints take JSON and the cookie is `SameSite=Strict` or `Lax`, CSRF exposure is small. On .NET 11, an automatic cross-origin CSRF check is added by default [S32].
- **Static files.** `MapStaticAssets` serves from a build-time manifest (`{AssemblyName}.staticwebassets.endpoints.json`) plus files in `wwwroot` on disk. It gives you build-time Brotli/Gzip and fingerprinting [S14]. Embedded resources aren't in that manifest, so they must be served with `UseStaticFiles` [S14]. For a literal single-file deploy, embed `wwwroot/**` with `GenerateEmbeddedFilesManifest` and serve it through `ManifestEmbeddedFileProvider` (package `Microsoft.Extensions.FileProviders.Embedded`, `IsTrimmable=true`, verified) [S39]. You lose automatic fingerprinting, so add a version query string or content hash yourself.
- **Localization.** Supported per the matrix [S2]. ILC embeds the project's satellite assemblies into the native binary via `--satellite`. A 2026 fix stopped leftover satellite DLLs from also being copied to publish [S15]. `ResourceManager` lookups work, but `Assembly.GetSatelliteAssembly` throws on AOT [S40]. **Trap:** the `webapiaot` template sets `<InvariantGlobalization>true</InvariantGlobalization>` (verified in template source) [S41]. In invariant mode, `PredefinedCulturesOnly` defaults to true, so creating `de-DE` throws [S16]. Set `InvariantGlobalization=false`. Linux hosts then need `libicu`; Windows 10 1903+ uses the OS ICU [S16][S42]. Keep the localized resources in the main app project, not a referenced library, to avoid the referenced-satellite gaps reported elsewhere [S15].
- **Rate limiting.** Supported [S2]. Use it on `/login` and `/register`.

## 2. Data access

**EF Core.** The docs page is titled "NativeAOT Support and Precompiled Queries (Experimental)". It says these are "highly experimental feature[s], and are not yet suited for production use" (page updated June 2026) [S17]. Limitations:
- No dynamically composed queries and no LINQ query syntax.
- Large generated code.
- Precompilation has to be re-run on every source change.
- Publish still emits AOT warnings.

The .NET 11 announcement lists no EF AOT progress [S43]. **Avoid EF Core for an AOT target.**

**Microsoft.Data.Sqlite (raw ADO.NET)** has no reflection in the hot path. 11.0.1 targets net10.0 and depends on SQLitePCLRaw 3.0.5 (NuGet nuspec) [S20].

**Dapper.AOT** (1.1.0, NuGet) replaces Dapper's runtime IL emit with source-generated interceptors. You enable it with `[module: DapperAot]` plus `InterceptorsNamespaces` [S18]. JamesNK's Dapper PR #2233 validated a net10.0 Dapper.AOT + Microsoft.Data.Sqlite sample publishing for win-x64 with zero IL diagnostics, and the Aspire dashboard uses Dapper.AOT + SQLite [S19]. One 2026 report found no interceptors generated, apparently because of how the package was referenced [S44]. So **gate CI on zero IL warnings**, and fall back to hand-written ADO.NET for any call the generator can't handle. Hand-written ADO.NET behind small repository classes is a perfectly fine default for a schema this size.

**Native SQLite.** SQLitePCLRaw 3.0 renamed the native package to `SourceGear.sqlite3`. `bundle_e_sqlite3` now just means config + native lib, and its versions track SQLite (3.53.x) [S21]. With `PublishAot` the managed code is one executable, but **`e_sqlite3.dll` / `libe_sqlite3.so` is still copied next to it**. P/Invokes are bound lazily unless you use `DirectPInvoke`. Static linking needs `<DirectPInvoke Include="e_sqlite3"/>` plus a `<NativeLibrary>` `.lib`/`.a` [S22]. Prebuilt static archives aren't shipped for win/linux-x64, so you'd compile the amalgamation yourself [S45]. Recommendation: ship "exe + one native lib" first, and add static linking later if a strict one-file binary matters.

**FTS5.** The e_sqlite3 build script defines `SQLITE_ENABLE_FTS5`, `FTS4`, `JSON1`, `RTREE` and `MATH_FUNCTIONS` [S23].

**sqlite-vec.** It describes itself as "pre-v1, so expect breaking changes". It lists no .NET binding [S24]. Loading it means `SqliteConnection.LoadExtension("vec0")` with the native binary on `PATH`/`LD_LIBRARY_PATH`, because SQLite calls the OS loader directly [S25]. That's an extra native file per RID. Since this is a native call, AOT isn't the problem; packaging is. For campaign-scale memory (thousands of chunks), BLOB-stored float vectors scored with `TensorPrimitives.CosineSimilarity` in C#, combined with FTS5 BM25, is simpler. Revisit sqlite-vec if retrieval gets slow.

## 3. LLM client

- **Official OpenAI SDK** (`OpenAI` 2.15.0). Its `Directory.Build.props` sets `IsAotCompatible=true` for net7.0+ (verified) [S26]. Issue #243 ("Not compatible with NativeAOT", beta.8) is closed [S46]. The README documents a custom `OpenAIClientOptions.Endpoint` for proxies and self-hosted OpenAI-compatible servers [S26].
- **Microsoft.Extensions.AI** (11.1.0). `src/Libraries/Directory.Build.props` sets `IsAotCompatible=true` for all libraries, including `Microsoft.Extensions.AI.OpenAI` (verified) [S27]. `AIFunctionFactory.Create` carries no `RequiresUnreferencedCode`. It reflects over the delegate's `MethodInfo` at run time, and there is no source generator for it [S28]. Under AOT you **must** pass `JsonSerializerOptions` backed by your own source-generated context: `AIJsonUtilities.DefaultOptions` throws `NotSupportedException` for unknown parameter types when reflection is disabled [S29].
- **Hand-rolled.** `System.Net.ServerSentEvents.SseParser` (in-box for net10/11) plus an STJ context for the `/v1/chat/completions` DTOs comes to about 200 lines [S47]. It gives full control over quirks.
- **Server quirks that matter whichever client you pick:**
  - llama.cpp returns HTTP 200 and puts errors inside the stream (e.g. context overflow) [S48].
  - Ollama's `/v1` layer has been reported to drop tool calls while streaming [S49].

**Recommendation.** Code the DM against `IChatClient`. Use the M.E.AI OpenAI adapter by default, and keep a thin custom `IChatClient` for servers that misbehave. Use **streaming without tools** for narration. Make separate **non-streaming** calls with JSON-schema/structured output (via a source-gen context) for memory updates and summaries. Don't depend on streamed tool calls.

## 4. Password hashing

`Microsoft.Extensions.Identity.Core` is part of the ASP.NET Core shared framework (`IsAspNetCoreApp`) and `IsTrimmable=true` (verified) [S9]. `PasswordHasher<TUser>` works without the rest of Identity. Its V3 format is PBKDF2-HMAC-SHA512 with a 128-bit salt, the iteration count embedded in the hash, and a default `IterationCount` of 100,000 [S10]. `VerifyHashedPassword` returns `SuccessRehashNeeded` when the stored count is lower than the configured one, so raising it later is painless [S10].

OWASP recommends **220,000** iterations for PBKDF2-HMAC-SHA512, or Argon2id at m=19 MiB, t=2, p=1 [S11]. Set `PasswordHasherOptions.IterationCount = 220_000` or higher. `Rfc2898DeriveBytes.Pbkdf2` is the equivalent BCL one-shot if you'd rather own the format.

Argon2 libraries exist (Konscious 1.3.1, Isopoh 2.0.0, Geralt 4.5.1, which wraps libsodium natively), but I found no AOT statement for them. They add a dependency, and in Geralt's case another native file, for marginal gain here.

## 5. Single-file AOT publish

- **Cross-OS compilation is not supported.** Build the Linux binary on Linux (CI runner, container, or WSL) and the Windows binary on Windows. Cross-architecture builds (x64↔arm64) work with the right toolchain [S50].
- **Prerequisites:**
  - Windows: VS "Desktop development with C++".
  - Linux: `clang`. Linux binaries run only on the same or newer distro, so build on an old-ish base image [S42].
- **Limitations** [S42]:
  - No `Assembly.LoadFile`, no Reflection.Emit.
  - Expressions run interpreted.
  - Struct generics are pre-instantiated, which increases size.
  - Single-file API incompatibilities apply (e.g. `Assembly.Location` is empty).
- **Debug symbols** go to a separate `.pdb`/`.dbg` [S42].
- **Size.** The official benchmark chart shows AOT as the smallest option but gives no number I could cite [S2]. Measure it in the spike.
- **Warnings as errors.** Use `TreatWarningsAsErrors` / `WarningsAsErrors` for the IL2xxx and IL3xxx codes, and `TrimmerSingleWarn=false` to see per-call warnings in packages [S51]. Set `VerifyReferenceAotCompatibility=true` to flag dependencies without `IsAotCompatible` metadata (IL3058). That metadata is new in .NET 10, so expect noise [S42].
- **Useful feature switches** [S51]: `UseSystemResourceKeys` (smaller exception text in `System.*`; app resx is unaffected), `EventSourceSupport=false`, and `Http3Support=false`. **Do not** set `InvariantGlobalization=true` (see §1).

## 6. Testing

- `PublishAot` only changes **publish**. `dotnet build/test` run JIT, so `WebApplicationFactory<Program>` works against a `CreateSlimBuilder` app [S2][S30]. Expose `public partial class Program`.
- WebApplicationFactory doesn't exercise the native binary. Add a CI job that runs `dotnet publish -r linux-x64` (warnings as errors) and black-box smoke tests the result: start the process, wait on `/health`, then hit endpoints with `HttpClient` [S31].
- Keep `PublishAot` in the csproj, not on the command line, so the analyzers run on every build [S42][S51].
- Fake the LLM behind `IChatClient` for deterministic tests.

## Risks / open questions

1. **Cookie auth isn't on the official "supported" list.** The code is trim-annotated, but a day-one spike (cookie login + DataProtection key persistence to disk + `/health`) must publish with zero warnings.
2. **Single file is "exe + e_sqlite3 lib"** unless you take on a custom static SQLite build per RID. Decide whether that matters.
3. **Dapper.AOT interceptor generation** has at least one 2026 failure report. Enforce zero IL warnings in CI and have an ADO.NET fallback.
4. **Globalization.** `InvariantGlobalization=false` makes Linux hosts depend on libicu. App-local ICU is an option if hosts lack it.
5. **OpenAI-compatible servers diverge** (error-in-stream, streamed tool calls, `reasoning_content` fields). Budget for a custom `IChatClient`.
6. **SSE vs SignalR.** SSE plus POST covers turn-based play. Revisit SignalR only if presence, typing indicators or client→server streaming are needed. If you do, remember: no `Hub<T>`.
7. **sqlite-vec** is pre-v1 with no NuGet. Defer it until brute-force retrieval measurably hurts.
8. **.NET 10 vs 11.** EOL is identical, so the choice is ecosystem maturity versus newer features. Document it in an ADR.

## Sources

- [S1] .NET support policy: https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core
- [S2] ASP.NET Core support for Native AOT: https://learn.microsoft.com/en-us/aspnet/core/fundamentals/native-aot?view=aspnetcore-10.0
- [S3] Request Delegate Generator: https://learn.microsoft.com/en-us/aspnet/core/fundamentals/aot/request-delegate-generator/rdg?view=aspnetcore-10.0
- [S4] What's new in ASP.NET Core 10: https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-10.0
- [S5] What's new in ASP.NET Core 9 (SignalR trimming/AOT): https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-9.0
- [S6] Cookies csproj / CookieExtensions.cs: https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authentication/Cookies/src/Microsoft.AspNetCore.Authentication.Cookies.csproj , https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authentication/Cookies/src/CookieExtensions.cs
- [S7] Identity `AddIdentity` RUC: https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Core/src/IdentityServiceCollectionExtensions.cs
- [S8] Identity Core `AddIdentityCore`: https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Extensions.Core/src/IdentityServiceCollectionExtensions.cs
- [S9] Microsoft.Extensions.Identity.Core csproj: https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Extensions.Core/src/Microsoft.Extensions.Identity.Core.csproj
- [S10] PasswordHasher / PasswordHasherOptions: https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Extensions.Core/src/PasswordHasher.cs , https://github.com/dotnet/aspnetcore/blob/main/src/Identity/Extensions.Core/src/PasswordHasherOptions.cs
- [S11] OWASP Password Storage Cheat Sheet: https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html
- [S12] Antiforgery csproj: https://github.com/dotnet/aspnetcore/blob/main/src/Antiforgery/src/Microsoft.AspNetCore.Antiforgery.csproj
- [S13] Antiforgery docs: https://learn.microsoft.com/en-us/aspnet/core/security/anti-request-forgery?view=aspnetcore-10.0
- [S14] Static files / MapStaticAssets: https://learn.microsoft.com/en-us/aspnet/core/fundamentals/static-files?view=aspnetcore-10.0
- [S15] dotnet/runtime #124191 (satellites embedded via ILC): https://github.com/dotnet/runtime/issues/124191 ; #86651: https://github.com/dotnet/runtime/issues/86651
- [S16] Globalization config (invariant, PredefinedCulturesOnly, ICU): https://learn.microsoft.com/en-us/dotnet/core/runtime-config/globalization
- [S17] EF Core NativeAOT & precompiled queries: https://learn.microsoft.com/en-us/ef/core/performance/nativeaot-and-precompiled-queries
- [S18] Dapper.AOT: https://github.com/DapperLib/DapperAOT , https://www.nuget.org/packages/Dapper.AOT
- [S19] Dapper PR #2233: https://github.com/DapperLib/Dapper/pull/2233
- [S20] Microsoft.Data.Sqlite 11.0.1 nuspec: https://api.nuget.org/v3-flatcontainer/microsoft.data.sqlite/11.0.1/microsoft.data.sqlite.nuspec
- [S21] SQLitePCLRaw v3 notes: https://github.com/ericsink/SQLitePCL.raw/blob/main/v3.md
- [S22] Native AOT interop (DirectPInvoke, NativeLibrary): https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop
- [S23] e_sqlite3 build defines (cb.cs `add_basic_sqlite3_defines`): https://github.com/ericsink/cb/blob/master/bld/cb.cs
- [S24] sqlite-vec: https://github.com/asg017/sqlite-vec
- [S25] Microsoft.Data.Sqlite extensions: https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/extensions
- [S26] openai-dotnet Directory.Build.props / README: https://github.com/openai/openai-dotnet/blob/main/Directory.Build.props , https://github.com/openai/openai-dotnet
- [S27] dotnet/extensions libraries props: https://github.com/dotnet/extensions/blob/main/src/Libraries/Directory.Build.props
- [S28] AIFunctionFactory.cs: https://github.com/dotnet/extensions/blob/main/src/Libraries/Microsoft.Extensions.AI.Abstractions/Functions/AIFunctionFactory.cs
- [S29] Microsoft.Extensions.AI.OpenAI package (AOT JSON guidance): https://www.nuget.org/packages/Microsoft.Extensions.AI.OpenAI ; dotnet/extensions #7921: https://github.com/dotnet/extensions/issues/7921
- [S30] Integration tests in ASP.NET Core: https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests
- [S31] FastEndpoints Native AOT testing guidance (secondary): https://fast-endpoints.com/docs/native-aot
- [S32] What's new in ASP.NET Core 11: https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-11 ; Announcing .NET 11: https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/
- [S33] ProblemDetailsJsonContext: https://github.com/dotnet/aspnetcore/blob/main/src/Http/Http.Extensions/src/ProblemDetailsJsonContext.cs
- [S34] Blazor AOT epic #70364: https://github.com/dotnet/aspnetcore/issues/70364 ; #69270: https://github.com/dotnet/aspnetcore/issues/69270
- [S35] MessagePack under NativeAOT: https://github.com/dotnet/runtimelab/issues/1625
- [S36] DataProtection XML encryptor suppressions: https://github.com/dotnet/aspnetcore/blob/main/src/DataProtection/DataProtection/src/XmlEncryption/EncryptedXmlDecryptor.cs
- [S37] PR #48082 DataProtection in trimmed apps: https://github.com/dotnet/aspnetcore/pull/48082
- [S38] Issue #47410: https://github.com/dotnet/aspnetcore/issues/47410
- [S39] Embedded file provider csproj: https://github.com/dotnet/aspnetcore/blob/main/src/FileProviders/Embedded/src/Microsoft.Extensions.FileProviders.Embedded.csproj
- [S40] GetSatelliteAssembly on AOT: https://github.com/dotnet/runtime/issues/136573
- [S41] webapiaot template csproj: https://github.com/dotnet/aspnetcore/blob/main/src/ProjectTemplates/Web.ProjectTemplates/WebApiAot-CSharp.csproj.in
- [S42] Native AOT deployment overview: https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/
- [S43] Announcing .NET 11: https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/
- [S44] Dapper.AOT no-interceptor report: https://github.com/generic-automation-and-it/smooth-llm-imposter/pull/128
- [S45] Static SQLite with NativeAOT (secondary): https://pileofhacks.dev/post/a-native-static-binary-with-sqlite-support-in-c/
- [S46] openai-dotnet #243: https://github.com/openai/openai-dotnet/issues/243
- [S47] SseParser: https://learn.microsoft.com/en-us/dotnet/api/system.net.serversentevents.sseparser
- [S48] llama.cpp #14566: https://github.com/ggml-org/llama.cpp/issues/14566
- [S49] Ollama "Tool Calling + Streaming Issue" #12557 (closed; verify fix in your Ollama version): https://github.com/ollama/ollama/issues/12557
- [S50] Native AOT cross-compilation: https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile
- [S51] Trimming options: https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/trimming-options
