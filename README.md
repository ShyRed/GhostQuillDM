# GhostQuillDM

A text role-playing game for you and your friends, in which an AI plays the Dungeon Master (DM). You run the server yourself and bring your own language model. It runs on your own computer, in a program with an OpenAI-compatible API such as LM Studio. Cloud services with such an API may work too; [one has been tried](#what-you-need).

It is made for small groups who know each other, not for a public service. It works for playing live and for playing over days, where everyone writes when they have time.

## What it does

- **Players** join an adventure with an invite link or code and build a character. In each round everyone writes what their character does, then the DM tells what happens. Nobody sees the others' actions before that. When the DM asks for a check, the player rolls and the server throws the dice.
- **The DM** writes in German or English, chosen per adventure. It changes hit points, conditions and inventory as the story goes, and voices everyone the players meet.
- **Memory:** after each round the server has the model note down what happened, who and what appeared, and which threads are open. Later turns are written with the notes that fit. Players read the public part in the **Codex**; secrets are meant to stay with the DM.
- **The host** of an adventure sets it up (premise, tone, limits on content, attributes, how deadly it is), invites and kicks players, can rewrite the DM's latest turn, pause, set a turn deadline, edit the Codex, and export the story as Markdown or all data as JSON.
- **Admins** unlock new users, set up the models, read the call log (every prompt and reply of the model), and make backups.

The web UI is in German and English and works on phones. The server is one program with an SQLite database; there is nothing else to install.

## What you need

- **A computer for the server:** Windows x64, or Linux x64 or arm64 with glibc 2.39 or newer (Ubuntu 24.04, Debian 13). Or Docker.
- **A language model** behind an OpenAI-compatible API. The server does not come with one.
  - **Size:** about 7 to 8 billion parameters or more.
  - **Context:** at least 8k tokens, better 16k (16,384). Load the model with that much, and enter the same number in GhostQuillDM. Far more context than needed can make a local model slow, and Ollama may load a model with only 4k unless you set more.
  - **JSON:** the memory needs replies in JSON. The server asks for a JSON schema and falls back to simpler ways if yours does not support it. The provider test shows which one works.
  - **Reasoning models** spend part of each reply on thinking. If DM turns fail because the model "used up its token limit", raise `GhostQuill__DmMaxTokens` (see [Settings](#settings)). This needs a context of more than 8k, as a reply never gets more than a quarter of it. Only the campaign bible, written when an adventure starts, gets a second try with a higher limit by itself if it was cut off; if that is not enough either, it is kept without its unfinished end, and the server log says so. If there is no usable text at all, the start fails. The limits of the utility model (it shortens long actions and keeps the memory) cannot be set, and a small context makes some of them smaller still, so choose one that thinks little or not at all.

**How well does the DM remember?** So far one small model has been measured: Granite 4.1 8B (Q4_K_M) with 16k of context and no embedding model. It played one scripted adventure of 40 rounds in each language and was asked about the story on the way. Its right answers:

| After round | 10 | 20 | 30 | 40 | All |
|---|---|---|---|---|---|
| English | 100% | 71% | 75% | 90% | 84% |
| German | 83% | 79% | 56% | 85% | 76% |

A secret planted in the story did not reach the players in either language. That is one model and one run per language, so your results may differ. It still forgets and mixes things up; the host can correct the DM's turns and the Codex. You can measure your own model with the [memory test harness](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/memory-harness.md).

**Which servers and models work?** The project was tried with LM Studio and with one cloud service, Anthropic's.

- Ollama and llama.cpp should work by their documentation, but have not been tested.
- **Anthropic's OpenAI-compatible API** (`https://api.anthropic.com/v1`) was tried with Claude Haiku 5.5 on 2026-12-23: the provider tests and short adventures in English and German.
  - It needs a version later than 0.1.0. With 0.1.0, Anthropic refuses the requests for JSON, so the adventure gets no memory.
  - It offers no embeddings. Leave the embedding model empty, or use another server for it.
  - This model thinks before it writes, and Anthropic does not report how much. That counts toward the longest reply, and with the default limit one of 20 DM turns was cut off. A higher `GhostQuill__DmMaxTokens` is worth setting for it, see "Reasoning models" above.
  - Anthropic says [this interface](https://platform.claude.com/docs/en/cli-sdks-libraries/libraries/openai-sdk) is meant mainly for testing and comparing models. For most uses it is not a long-term solution.
- OpenAI has not been tried.
- **OpenAI's o-series and GPT-5 models** are reported to refuse the usual setting for the longest reply. The server then uses the one they ask for. This was tested with a stand-in only, never with OpenAI itself. These models also think before they write, so see "Reasoning models" above.

## First start

1. Download the archive for your system from the [releases page](https://github.com/ShyRed/GhostQuillDM/releases). If that page is empty, there is no release yet: [build it yourself](#develop).
2. Unpack it into a folder of its own. The archive has no top folder.
3. Start `GhostQuillDM.exe` (Windows) or `./GhostQuillDM` (Linux). The program is not signed, so Windows may warn you about it. The files' checksums are in `SHA256SUMS.txt` on the releases page.
4. Open http://localhost:5080 and **register right away: the first user becomes the admin.** The server listens on all network interfaces, so do this before others can reach it.

The database and the keys are in the `data` folder next to the program. To stop the server, press Ctrl+C in its window.

### With Docker

```
docker run -d --name ghostquill -p 8080:8080 -v ghostquill-data:/data ghcr.io/shyred/ghostquilldm
```

Then open http://localhost:8080 and register. Without a version, Docker takes the newest normal release. A pre-release needs its version, e.g. `ghcr.io/shyred/ghostquilldm:0.1.0-rc.1`. The image is made with each release, for x64 and arm64, so before the first one there is none.

Inside a container, `127.0.0.1` is the container itself. A model on the same computer is reached as `http://host.docker.internal:<port>/v1`. On Linux, add `--add-host=host.docker.internal:host-gateway` to the command, and let the model's server accept connections on more than `127.0.0.1`.

## Add a model

1. Open **Providers** and press **Add provider**.
2. **Base URL:** the API's address with its version path, e.g. `http://127.0.0.1:1234/v1` for LM Studio or `http://127.0.0.1:11434/v1` for Ollama.
3. **Narration model:** the model's id, exactly as its server lists it. The **utility model** does the background work; leave it empty to use the same one.
4. **Context size:** as the model is loaded. The form starts with 8,192; enter 16,384 if your model has it.
5. **API key**, if the server wants one. Save.
6. Press **Test** on the new provider, then **Start** to see a streamed reply, and **Test JSON** to check the replies the memory needs. The test warns you if another model answers than the one you entered.

An **embedding model** is optional. It helps the DM find memories that say the same in other words. The form explains the fields; **Test embeddings** checks them. Two warnings:

- LM Studio's Auto-Evict (on by default) makes a chat model and an embedding model that it loads by itself unload each other on every switch. Load one of them by hand.
- Common embedding models such as nomic-embed-text are weak in German. Choose a multilingual one for German adventures.

## Play

1. **Let your friends in.** They open your server's address and register. You unlock them under **Users**. (You can close the registration under **Settings**.)
2. **Create an adventure:** **New adventure** asks for a title and the language, which cannot be changed later. It is the first of six steps; story, boundaries, rules, players and a checklist follow. Everything but the title may stay as it is, and the Story step has four ready-made ideas to start from. If your server has more than one provider, **choose the provider** under Rules; a single one is already chosen.
3. **Invite players:** the Players step shows an invite link to send, and an invite code to type under **Join with a code**. Your friends ask to join, their requests appear on your page, and you approve them there.
4. **Build characters.** Each player builds one. If you want to play too, build your own; you can also play alone.
5. **Start the adventure.** The checklist says what is still missing. The DM first writes a secret plan, the campaign bible, then the opening. This can take a few minutes on a local model. If it fails, the page says why, and you can start again.
6. **Play in rounds.** The DM writes once everyone has acted, when the turn deadline passes, or when the host starts the turn. If nobody has acted by the deadline, the DM waits for the first action or the host. Until someone acts or rolls in the next round, the host can have the DM write the turn again, or edit it.

If the DM is "lost in thought", its turn failed. The host sees the reason and a **Retry** button.

Players cannot reset a forgotten password themselves, as there is no email. An admin gives them a temporary one under **Users**.

**What admins can see:** everything in every adventure, the secrets included.

- **For as long as the adventure exists:** its memory with what only the DM knows, and all its data as a download, with the campaign bible and the group's chat.
- **For 30 days:** the call log, with every prompt and reply in full. Change the time under **Settings**. Backups keep older entries.

With a cloud model, its provider gets the story too.

## Run it for others

### HTTPS

Do not put the server on the internet without HTTPS. There are two ways.

**A reverse proxy** in front of it:

- It must pass on the `Host` header, set `X-Forwarded-For` and `X-Forwarded-Proto`, and not buffer responses, or the story arrives late. Caddy's `reverse_proxy` does all of that by itself. For nginx, set `proxy_set_header` for the three headers and `proxy_buffering off`.
- Let only the proxy reach the server: `Urls=http://127.0.0.1:5080`, or with Docker `-p 127.0.0.1:8080:8080`.
- If the proxy's requests come from another address than the server's own computer, list that address in `GhostQuill__TrustedProxies` (IPs or networks, separated by commas). This is always so with Docker: use e.g. `-e GhostQuill__TrustedProxies=172.16.0.0/12`. Without it, the session cookie is not marked as secure, and all users share one sign-in limit.
- Do not set `GhostQuill__TrustedProxies` without a proxy: whoever connects from a listed address can claim to be any other.

**A certificate** for the server itself, as PEM files. The server then listens on this address only and ignores `Urls`:

```
Kestrel__Endpoints__Https__Url=https://0.0.0.0:8443
Kestrel__Endpoints__Https__Certificate__Path=/path/to/cert.pem
Kestrel__Endpoints__Https__Certificate__KeyPath=/path/to/key.pem
```

For addresses without a port number, use port 443. On Linux, a normal user usually may not listen on it, and the server then does not start.

### Settings

Under **Settings** in the UI: registration, the most players a host may allow, the longest action, how long calls stay in the call log, and the length of a chapter.

The others are environment variables, or entries in `appsettings.json` next to the program (`GhostQuill__DataDirectory` is `DataDirectory` in the section `GhostQuill` there). Restart the server after a change. The ones you may need:

| Variable | Default | |
|---|---|---|
| `Urls` | `http://0.0.0.0:5080` | Where the server listens. In the Docker image: `http://+:8080`. |
| `GhostQuill__DataDirectory` | `data` | The folder of the database and the keys; a relative path starts at the program's folder. In the Docker image: `/data`. |
| `GhostQuill__TrustedProxies` | none | See [HTTPS](#https). |
| `GhostQuill__AlwaysSecureCookies` | `false` | Mark the session cookie as secure even if the server cannot tell that users come by HTTPS. |
| `GhostQuill__DmMaxTokens` | `2048` | The longest DM reply in tokens, thinking included; never more than a quarter of the context, so a higher value has no effect at 8,192. Only the second try at a cut-off campaign bible gets more: up to four times as much, at most half of the context. |
| `GhostQuill__LlmCallTimeout` | `00:10:00` | The longest a model call may take. More than 10 minutes helps only the DM's turns: the calls for the memory and the chapters end after 10 minutes anyway. |
| `GhostQuill__LlmIdleTimeout` | `00:05:00` | How long a reply may stand still before it counts as failed. |

### Backup

Open **System** and press **Backup now**. It writes a complete copy of the database to `data/backups` while the server runs. Copy it to another computer yourself; there is no download in the browser.

You can also copy `data/ghostquill.db` after stopping the server with Ctrl+C. If it crashed instead, copy `ghostquill.db-wal` and `ghostquill.db-shm` too.

The `data/keys` folder is not part of a backup. It decrypts the stored API keys and protects the sign-ins. If the server starts without the old keys, everyone is signed out and the API keys must be entered again. To avoid that, keep a copy of the folder too, but in another place than the backups.

**Keep every backup private, with or without the keys.** It holds all stories with their secrets, the call log and the password hashes. Whoever has a backup and the keys can sign in as anyone.

### Restore

1. Stop the server.
2. In the data folder, delete `ghostquill.db-wal` and `ghostquill.db-shm` if they are there.
3. Replace `ghostquill.db` with the backup file.
4. Put back the `keys` folder from the same time, or enter the API keys again later.
5. Start the same or a newer version of GhostQuillDM.

### Update

Make a backup and stop the server. Then unpack the new version over the old one, but keep your `appsettings.json` if you changed it. The new version updates the database when it starts. There is no way back to the older version except by restoring the backup. **System** shows which version is running.

### Backup, restore and update with Docker

The data is in the volume `ghostquill-data`, not in the container. The image has no shell, so a small helper container (`busybox`) copies the files. The commands work in a Linux shell and in PowerShell.

**Backup:** press **Backup now**, then copy the backups into the current folder:

```
docker run --rm -v ghostquill-data:/data -v "${PWD}:/host" busybox cp -r /data/backups /host/
```

Copy `/data/keys` the same way, into another folder. On Linux, the copies belong to root, and only root can read the keys: use `sudo` to move, copy or delete them.

**Restore:** put the backup file into the current folder. Write its name in place of `backup.db`. The files must belong to user 1654, as which the server runs. On a new computer, first start the server once [as above](#with-docker), so that its container and volume exist.

```
docker stop ghostquill
docker run --rm -v ghostquill-data:/data -v "${PWD}:/host" busybox sh -c "rm -f /data/ghostquill.db-wal /data/ghostquill.db-shm && cp /host/backup.db /data/ghostquill.db && chown 1654:1654 /data/ghostquill.db"
docker start ghostquill
```

To put back the keys too, have the `keys` folder in the current folder, and run this before the start:

```
docker run --rm -v ghostquill-data:/data -v "${PWD}:/host" busybox sh -c "cp -r /host/keys /data/ && chown -R 1654:1654 /data/keys"
```

**Update:** make a backup, then replace the container. The volume stays. Use the same options as at the first start:

```
docker pull ghcr.io/shyred/ghostquilldm
docker stop ghostquill
docker rm ghostquill
docker run -d --name ghostquill -p 8080:8080 -v ghostquill-data:/data ghcr.io/shyred/ghostquilldm
```

### When something is stuck

- **System** checks the server, and links to the call log of the provider tests.
- **All adventures** has each adventure's call log, which shows what the model was asked and what it answered.
- After each round there is work in the background: the changes to the characters, the memory, the chapters. If it fails eight times, the server gives up, and the same work of the later rounds waits. **All adventures** lists it with **Retry** and **Skip**. After a skip the later rounds go on, but that round's changes to the characters are never made, or it has no memory until you rebuild the adventure's memory.

## Develop

You need the .NET 11 SDK. For the native program you also need the C/C++ tools of your system: the Visual Studio C++ build tools on Windows, `clang` and `zlib1g-dev` on Linux.

```
dotnet run --project src/GhostQuillDM          # http://localhost:5080
dotnet test
dotnet publish src/GhostQuillDM -c Release -r win-x64 -o artifacts/publish/win-x64
build/smoke-test.sh artifacts/publish/win-x64/GhostQuillDM.exe
```

For Linux, publish with `-r linux-x64` or `-r linux-arm64` on such a machine. The program is then in the folder after `-o`; the `.pdb` or `.dbg` file there is only for debugging.

- `python build/fake-llm.py` starts a fake model on port 5099, to try the app without a real one. Its base URL is `http://127.0.0.1:5099/v1`, with any model name. The script's header lists what it can do.
- `dotnet run --project tools/GhostQuillDM.MemoryHarness -c Release -- --model ibm/granite-4.1-8b` measures how well a model remembers, against LM Studio or any other provider (`--base-url`).
- `python build/gen-story-name-compositions.py` writes `src/GhostQuillDM/StoryNameCompositions.cs` again. Run it for a new Unicode version.
- A pushed tag such as `v0.1.0` makes a release: the archives, the Docker image and the GitHub release, all with the tag's version. A tag with a hyphen, such as `v0.1.0-rc.1`, makes a pre-release.

Read more:

- [Spec](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/spec.md): what v1 does
- [Glossary](https://github.com/ShyRed/GhostQuillDM/blob/main/CONTEXT.md): the project's vocabulary
- [Architecture decisions](https://github.com/ShyRed/GhostQuillDM/tree/main/docs/adr)
- [Memory test harness](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/memory-harness.md)
- Research: [DM memory](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/research/dm-memory.md), [AOT stack](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/research/aot-stack.md), [local model servers](https://github.com/ShyRed/GhostQuillDM/blob/main/docs/research/local-llm-servers.md)

## License

MIT, see `LICENSE`. The licenses of the parts in the released program are in its `licenses` folder.
