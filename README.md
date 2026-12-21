# GhostQuillDM

A self-hosted multiplayer text RPG where an AI plays the Dungeon Master. Built with C# / ASP.NET Core as a single Native AOT executable with SQLite storage and a built-in web UI, in German and English. It works with any OpenAI-compatible endpoint, from OpenAI to local llama.cpp, Ollama or LM Studio.

Status: walking skeleton. Accounts, admin tools, LLM provider setup and streaming work; adventures come next.

## Run it

Download a release archive for your platform, unpack it, and start `GhostQuillDM` (or `GhostQuillDM.exe`). Open http://localhost:5080 and register: the first user becomes the admin. The SQLite database and keys live in the `data` folder next to the executable. Change the folder with `GhostQuill__DataDirectory` and the address with `Urls` (environment variables or `appsettings.json`).

The first person to register becomes the admin, so register right after the first start, before the server is reachable by others.

Linux binaries need glibc 2.39 or newer (Ubuntu 24.04, Debian 13).

**HTTPS:** put the server behind a reverse proxy, or configure a certificate for Kestrel (`Kestrel__Endpoints__Https__Url`, `...__Certificate__Path`, `...__Certificate__KeyPath`). If the proxy isn't on the same machine (e.g. another container), list it in `GhostQuill__TrustedProxies` (IPs or networks, e.g. `172.16.0.0/12`). Otherwise the session cookie isn't marked Secure and all users share the proxy's sign-in rate limit.

**Backups:** as an admin, open **Admin → System** and press **Backup now**. It writes a consistent copy of the database to `data/backups/` while the server keeps running. Alternatively, copy `data/ghostquill.db` after a clean stop (after a crash, copy `ghostquill.db-wal` and `ghostquill.db-shm` along with it). `data/keys` decrypts the stored provider API keys and is not part of a backup: keep it out of backups that might leak, and keep a separate copy if you want to restore the API keys too.

**Restore:** stop the server, delete `ghostquill.db-wal` and `ghostquill.db-shm` if they exist, replace `ghostquill.db` with the backup file, and put back the `keys` folder from the same time (or enter the API keys again). Use the same or a newer version of GhostQuillDM. With Docker, the file must be owned by the container's user (`$APP_UID`).

With Docker:

```
docker run -p 8080:8080 -v ghostquill-data:/data -e GhostQuill__TrustedProxies=172.16.0.0/12 ghcr.io/shyred/ghostquilldm
```

Under **Admin → Providers**, add any OpenAI-compatible endpoint, with the base URL including its version path (e.g. `http://127.0.0.1:11434/v1` for Ollama; write `127.0.0.1` rather than `localhost` for a server on the same machine, because on Windows `localhost` tries IPv6 first and can cost two seconds per connection). Use **Test** there to watch a streamed reply, and **Test JSON** to check that the utility model can answer in JSON.

Optionally, give a provider an **embeddings** model (with its dimension, e.g. 768, and for nomic-embed-text the `nomic` prefix scheme), and a base URL of its own if the embeddings come from another server (llama.cpp needs a second instance started with `--embedding`). Memory retrieval then also scores how alike memories and the round are; **Test embeddings** checks the dimension and the model that answers. Two warnings: with LM Studio's Auto-Evict (the default), a chat model and an embedding model that are both loaded just in time unload each other on every switch, so load one of them by hand; and common embedding models such as nomic-embed-text are weak in German, so pick a multilingual one for German adventures (full-text search stays the main signal either way).

Every LLM call is logged with its full prompt and reply, tokens and timing, for admins only: open an adventure's call log under **Admin → All adventures**. Entries are deleted after 30 days; change that under **Admin → Settings**, which also holds registration, the max players ceiling, the longest action and the chapter length.

When the background work of a final DM turn (applying its mechanics, the Archivist's memory) fails on every try, it is given up and holds back the same work for that adventure's later rounds. **Admin → All adventures** lists it with **Retry** and **Skip**: skipping lets the later rounds go ahead, but that round's mechanics are never applied, and its memory is missing until you rebuild the adventure's memory from it.

## Develop

Requires the .NET 11 SDK. Native AOT publishing also needs the platform's C/C++ toolchain (Visual Studio C++ build tools on Windows, `clang` and `zlib1g-dev` on Linux).

```
dotnet run --project src/GhostQuillDM          # http://localhost:5080
dotnet test
dotnet publish src/GhostQuillDM -c Release -r win-x64 -o artifacts/publish/win-x64
build/smoke-test.sh artifacts/publish/win-x64/GhostQuillDM.exe
```

`python build/fake-llm.py` starts a fake LLM on port 5099 for trying out the provider tests without a real model (see the script's header for its markers, e.g. a model named `wrong-model` to see the substitution warning).

`dotnet run --project tools/GhostQuillDM.MemoryHarness -c Release -- --model ibm/granite-4.1-8b` plays the scripted long adventures of the memory test harness against LM Studio (or any OpenAI-compatible provider, `--base-url`) and writes a report of how well the model remembers; see [docs/memory-harness.md](docs/memory-harness.md). It is not part of CI.

`python build/gen-story-name-compositions.py` regenerates `src/GhostQuillDM/StoryNameCompositions.cs`, the letter compositions story names use (ADR-0023), from the running Python's Unicode data; run it when moving to a new Unicode version.

- [Spec](docs/spec.md): what v1 does
- [Glossary](CONTEXT.md): the project's vocabulary
- [Architecture decisions](docs/adr/)
- [Memory test harness](docs/memory-harness.md)
- Research: [DM memory](docs/research/dm-memory.md), [AOT stack](docs/research/aot-stack.md)
