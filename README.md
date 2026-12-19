# GhostQuillDM

A self-hosted multiplayer text RPG where an AI plays the Dungeon Master. Built with C# / ASP.NET Core as a single Native AOT executable with SQLite storage and a built-in web UI, in German and English. It works with any OpenAI-compatible endpoint, from OpenAI to local llama.cpp, Ollama or LM Studio.

Status: walking skeleton. Accounts, admin tools, LLM provider setup and streaming work; adventures come next.

## Run it

Download a release archive for your platform, unpack it, and start `GhostQuillDM` (or `GhostQuillDM.exe`). Open http://localhost:5080 and register: the first user becomes the admin. The SQLite database and keys live in the `data` folder next to the executable. Change the folder with `GhostQuill__DataDirectory` and the address with `Urls` (environment variables or `appsettings.json`).

The first person to register becomes the admin, so register right after the first start, before the server is reachable by others.

Linux binaries need glibc 2.39 or newer (Ubuntu 24.04, Debian 13).

**HTTPS:** put the server behind a reverse proxy, or configure a certificate for Kestrel (`Kestrel__Endpoints__Https__Url`, `...__Certificate__Path`, `...__Certificate__KeyPath`). If the proxy isn't on the same machine (e.g. another container), list it in `GhostQuill__TrustedProxies` (IPs or networks, e.g. `172.16.0.0/12`). Otherwise the session cookie isn't marked Secure and all users share the proxy's sign-in rate limit.

**Backups:** `data/ghostquill.db` holds everything. `data/keys` decrypts the stored provider API keys: keep it out of backups that might leak, and keep a separate copy if you want to restore the API keys too.

With Docker:

```
docker run -p 8080:8080 -v ghostquill-data:/data -e GhostQuill__TrustedProxies=172.16.0.0/12 ghcr.io/shyred/ghostquilldm
```

Under **Admin → Providers**, add any OpenAI-compatible endpoint, with the base URL including its version path (e.g. `http://localhost:11434/v1` for Ollama). Use **Test** there to watch a streamed reply.

## Develop

Requires the .NET 11 SDK. Native AOT publishing also needs the platform's C/C++ toolchain (Visual Studio C++ build tools on Windows, `clang` and `zlib1g-dev` on Linux).

```
dotnet run --project src/GhostQuillDM          # http://localhost:5080
dotnet test
dotnet publish src/GhostQuillDM -c Release -r win-x64 -o artifacts/publish/win-x64
build/smoke-test.sh artifacts/publish/win-x64/GhostQuillDM.exe
```

`python build/fake-llm.py` starts a fake streaming LLM on port 5099 for trying out the provider test without a real model.

- [Spec](docs/spec.md): what v1 does
- [Glossary](CONTEXT.md): the project's vocabulary
- [Architecture decisions](docs/adr/)
- Research: [DM memory](docs/research/dm-memory.md), [AOT stack](docs/research/aot-stack.md)
