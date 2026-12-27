#!/usr/bin/env bash
# Smoke-tests a published (Native AOT) GhostQuillDM binary: the platform checks, the embedded UI, cookie sign-in,
# Data Protection keys surviving a restart, the cross-origin guard, LLM streaming over SSE, the adventure and character APIs, the
# adventure stream with OOC chat and Last-Event-ID replay, starting an adventure (campaign bible and the streamed opening), the
# player phase (an action, the DM turns of rounds 1 and 2), a condensed long action read by round 3's DM turn, the edit window (round 3's turn
# regenerated, edited, then final with round 4's first action), story slices, DM failures (round 5's turn written on the automatic retry, round 6's
# failing twice and written on the host's Retry), the call log read by the admin, the JSON chat's fallback chain (#16), a model that refuses max_tokens (#82), mechanical tags
# (hidden on the stream, applied at final, a broken one extracted) and a check rolled by the server (#13), the token totals of host and
# admin (#29), a turn deadline starting a DM turn and waiting for the first action when nobody acted (#12), the adventure list's "your turn" and
# "needs you" badges for a player and the host (#28), the Archivist's memories,
# threads and entity cards (with their history) of every final turn, read back by the admin and rebuilt (#17, #18), a later DM turn's prompt
# reading the round summaries and a triggered card with the model's calibration stored (#19) and retrieved facts (#20), the host ending a chapter
# whose summary and the synopsis that later prompt reads too, also after the rebuild (#21), a provider's embeddings endpoint tested, the memories
# embedded in the background and a regenerated DM turn's retrieval lifted by the cosine (#24), the Codex read by a player without anything
# DM-only and the host's pinned edit of a card that a later Archivist pass and the rebuild keep, and finishing closing the last chapter (#22),
# the server settings and a
# given-up turn final job listed and skipped (#30), "Backup now" (SQLite online backup), why a call to an unreachable provider failed (#65), the
# fake LLM's connection log of a refused call (#78) and Kestrel HTTPS from configuration. Needs bash, curl, python, openssl and GNU coreutils' timeout. Usage: build/smoke-test.sh <path-to-binary>
# SMOKE_VERSION, if set, is the version the binary must have (without its commit), e.g. 0.1.0 for a release (#80).
set -euo pipefail
# fail() writes to the script's own stderr, kept here: a timeout ending the test inside a command run with 2>/dev/null still says why.
exec 3>&2
# On Windows (Git Bash), MSYS2_ARG_CONV_EXCL='*' would stop the conversion of /tmp paths for the native curl: unset it here.
unset MSYS2_ARG_CONV_EXCL

BIN="$1"
PORT="${SMOKE_PORT:-5181}"
URL="http://127.0.0.1:${PORT}"
WORK="$(mktemp -d)"
JAR="$WORK/cookies.txt"
export GhostQuill__DataDirectory="$WORK/data"
export Urls="$URL"
# Turn deadlines (#12) may be as short as 2 seconds here, so one passes during the test; the server's minimum is 5 minutes.
export GhostQuill__TurnDeadlineMinimum="00:00:02"
# The background embedding of memories (#24) looks for memories without a vector every second and backfills ten calls a second.
export GhostQuill__EmbeddingSweepInterval="00:00:01"
export GhostQuill__EmbeddingBatchInterval="00:00:00.100"
# A turn-final job may fail now and then (the Archivist's or a chapter close's call to the fake LLM failing for whatever reason; in #63, once
# with connection_failed, probably for the reason found in #78, which is not proven). It is tried again after a second, doubling, rather than after 30 s: the waits for the memory below
# then cover a retry or two.
export GhostQuill__TurnFinalRetryDelay="00:00:01"
PID=""
LLM_PID=""
LLM_PORT="${SMOKE_LLM_PORT:-5199}"
LLM_LOG="$WORK/fake-llm.log"
HERE="$(cd "$(dirname "$0")" && pwd)"

# Waits for a process told to stop (await_exit <pid> <name>): one still there after EXIT_TIME seconds is killed, and the call returns 1, so
# a hung shutdown can neither hang the test nor pass unnoticed (#57).
EXIT_TIME=30
await_exit() {
  local deadline=$((SECONDS + EXIT_TIME)) hung=0
  while kill -0 "$1" 2>/dev/null && (( SECONDS < deadline )); do sleep 0.2; done
  if kill -0 "$1" 2>/dev/null; then
    hung=1
    echo "-- the $2 (process $1) did not stop within ${EXIT_TIME} s: killed" >&3
    kill -KILL "$1" 2>/dev/null || true
  fi
  wait "$1" 2>/dev/null || true
  return "$hung"
}

# On the way out a hung process is killed and reported, and the exit goes on.
cleanup() {
  if [[ -n "$PID" ]]; then kill "$PID" 2>/dev/null || true; await_exit "$PID" server || true; fi
  if [[ -n "$LLM_PID" ]]; then kill "$LLM_PID" 2>/dev/null || true; await_exit "$LLM_PID" "fake LLM server" || true; fi
  # Streams still being read when a step failed would keep files of the work folder open.
  jobs -p | xargs -r kill 2>/dev/null || true
  rm -rf "$WORK"
}
trap cleanup EXIT

# The call log's failed calls (#65), oldest first, for fail(): when, purpose, adventure, round, outcome with its HTTP status, and why a connection
# failed or a wait ran out. That kind is what LlmGateway puts before the first colon of such a call's error; the rest of the error, the prompt
# and the reply are never printed. Read from the database file, so it works with the server hung or gone; bounded, and it fails silently but for a line.
failed_calls() {
  local db="$GhostQuill__DataDirectory/ghostquill.db"
  # Before the fake LLM server starts there is neither a call nor $PYTHON.
  if [[ -z "${PYTHON:-}" || ! -f "$db" ]]; then return 0; fi
  echo "-- the call log's failed calls:" >&3
  timeout -k 5 20 "$PYTHON" - "$db" >&3 2>/dev/null <<'PY' || echo "(the call log could not be read)" >&3
import re, sqlite3, sys
LIMIT = 40
FAILED = "outcome NOT IN ('ok', 'cancelled', 'json_mode_unsupported', 'token_cap_unsupported', 'schema_bounds_unsupported')"
db = sqlite3.connect(f"file:{sys.argv[1]}?mode=ro", uri=True, timeout=5)
(calls, failed) = db.execute(f"SELECT COUNT(*), COALESCE(SUM({FAILED}), 0) FROM call_log").fetchone()
rows = db.execute(f"SELECT at, purpose, adventure_id, round, outcome, http_status, error FROM call_log WHERE {FAILED} ORDER BY id DESC LIMIT {LIMIT}").fetchall()
for at, purpose, adventure, round_number, outcome, status, error in reversed(rows):
    kind = None
    if outcome in ("connection_failed", "connection_lost", "timeout"):
        kind = re.match(r"([A-Za-z]+(?:, [A-Za-z]+)*): ", error or "")
    why = kind[1] if kind else f"HTTP {status}" if status else None
    print(f"{at} {purpose}, adventure {adventure or 'none'}, round {'none' if round_number is None else round_number}: {outcome}{f' ({why})' if why else ''}")
print(f"({failed} of {calls} calls" + (f", the last {LIMIT} shown)" if failed > LIMIT else ")"))
PY
}

# On failure, the server's last log lines, the failed LLM calls and what the fake LLM saw of its connections (#78) go along (the work folder is removed
# on exit), with the time, so a hang or a crash can be told apart and a failed call explained. A whole run logs about 300 lines of connections.
fail() {
  echo "SMOKE FAIL ($(date -u +%H:%M:%S)): $*" >&3
  if [[ -f "$WORK/server.log" ]]; then echo "-- last lines of the server log:" >&3; tail -n 60 "$WORK/server.log" >&3; fi
  if [[ -n "$PID" ]] && ! kill -0 "$PID" 2>/dev/null; then echo "-- the server process is gone" >&3; fi
  failed_calls || true
  if [[ -f "$LLM_LOG" ]]; then echo "-- last lines of the fake LLM's connection log:" >&3; tail -n 400 "$LLM_LOG" >&3; fi
  if [[ -n "$LLM_PID" ]] && ! kill -0 "$LLM_PID" 2>/dev/null; then echo "-- the fake LLM's process is gone" >&3; fi
  exit 1
}

# For a command run under timeout (fail_bounded $? <what> <message>): says it ran past its limit when timeout stopped it (exit 124).
fail_bounded() {
  if (( $1 == 124 )); then fail "$2 ran past its ${SLOW_TIME} s limit"; fi
  fail "$3"
}

# Every request is bounded (#57), so a stalled connection or reply fails its step instead of hanging the job: CONNECT_TIME to connect, and
# CURL_MAX_TIME in all for a plain request or SLOW_TIME (as CURL_MAX_TIME=$SLOW_TIME curl ...) for one that waits on the server's work (an LLM
# call, a backup). A call passing its own --max-time or -m (a stream read for a while, a probe in a wait loop with PROBE_TIME) expects it to
# run out: its bound comes last and wins, unreported. Otherwise a timeout names the script's line and the URL (the last argument) and ends the
# test, also from a poll loop or a pipe. A request in the background runs as "command curl" with its own --max-time: through this function,
# killing it would leave the real curl running.
CONNECT_TIME=10
CURL_MAX_TIME=60
SLOW_TIME=180
PROBE_TIME=5
curl() {
  local rc=0 arg where
  command curl --connect-timeout "$CONNECT_TIME" --max-time "$CURL_MAX_TIME" "$@" || rc=$?
  (( rc == 28 )) || return "$rc"
  for arg in "$@"; do
    case "$arg" in --max-time | --max-time=* | -m | -m[0-9]*) return "$rc" ;; esac
  done
  # The script's own line; a call made in a helper names the helper and its line too.
  where="line ${BASH_LINENO[-2]}"
  if (( ${#FUNCNAME[@]} > 2 )); then where+=" (in ${FUNCNAME[1]}, line ${BASH_LINENO[0]})"; fi
  echo "${where}: ${*: -1} did not answer (curl exit 28, limits: connect ${CONNECT_TIME} s / max ${CURL_MAX_TIME} s)" >"$WORK/timed-out.txt"
  kill -USR1 $$
  return "$rc"
}
trap 'fail "request timed out, $(cat "$WORK/timed-out.txt")"' USR1

start() {
  "$BIN" >"$WORK/server.log" 2>&1 &
  PID=$!
  wait_for curl -fsS --max-time "$PROBE_TIME" "$URL/health" && return 0
  cat "$WORK/server.log" >&2
  fail "server did not become healthy within ${WAIT_TIME} s"
}

stop() { kill "$PID"; await_exit "$PID" server || fail "the server did not stop within ${EXIT_TIME} s of SIGTERM"; PID=""; }

# grep -q for the end of a pipe: it reads the whole input before it answers. grep -q stops at its first match, and with pipefail the curl
# writing into it then fails with "broken pipe" whenever the body is larger than the pipe's buffer (the i18n dictionaries are), as on Linux CI.
grep_q() { grep -c "$@" >/dev/null; }

# Waits until a command succeeds (up to WAIT_TIME seconds), e.g. a port starting to answer on a slow runner; a probe passes its own short bound.
WAIT_TIME=30
wait_for() {
  local deadline=$((SECONDS + WAIT_TIME))
  while (( SECONDS < deadline )); do
    if "$@" >/dev/null 2>&1; then return 0; fi
    sleep 0.2
  done
  return 1
}

# On Windows, timeout must be Git Bash's /usr/bin/timeout (GNU coreutils), ahead of System32's timeout.exe on the PATH.
timeout --version >/dev/null 2>&1 || fail "GNU coreutils' timeout is needed (on Windows, Git Bash's /usr/bin ahead of System32 on the PATH)"

echo "== self-check"
timeout "$SLOW_TIME" "$BIN" --self-check | tee "$WORK/self-check.json" || fail_bounded $? "the self-check" "the self-check failed"
grep -q '"nativeAot":true' "$WORK/self-check.json" || fail "binary is not native AOT"
grep -q '"allPassed":true' "$WORK/self-check.json" || fail "platform checks failed"
# Up to the commit: "0.1.0+<commit>", whose + is written as \u002B here.
version="$(sed -nE 's/.*"version":"([^"\\+]+).*/\1/p' "$WORK/self-check.json")"
if [[ -z "$version" || "$version" != "${SMOKE_VERSION:-$version}" ]]; then fail "the binary's version is '$version', expected ${SMOKE_VERSION:-any}"; fi

echo "== start"
start

echo "== embedded UI"
curl -fsS "$URL/" | grep_q 'js/app.js' || fail "index.html not served"
curl -fsS "$URL/i18n/de.json" | grep_q '"Anmelden"' || fail "German dictionary not served"

echo "== first user becomes admin"
curl -fsS -c "$JAR" -H 'Content-Type: application/json' \
  -d '{"username":"smoke","password":"smoke-test-password","uiLanguage":"en"}' \
  "$URL/api/auth/register" | tee "$WORK/me.json"
echo
grep -q '"isAdmin":true' "$WORK/me.json" || fail "first user is not admin"

echo "== restart keeps the session (Data Protection keys on disk)"
stop
start
curl -fsS -b "$JAR" "$URL/api/admin/diagnostics" | tee "$WORK/diag.json"
echo
grep -q '"nativeAot":true' "$WORK/diag.json" || fail "server is not running native AOT"
grep -q '"allPassed":true' "$WORK/diag.json" || fail "server-side checks failed"

echo "== cross-origin requests are rejected"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X POST -H 'Sec-Fetch-Site: cross-site' "$URL/api/admin/users/1/lock")"
[[ "$STATUS" == "403" ]] || fail "cross-site POST returned $STATUS instead of 403"

echo "== LLM stream relayed over SSE"
PYTHON="$(command -v python3 || command -v python || true)"
[[ -n "$PYTHON" ]] || fail "python is needed for the fake LLM server"
FAKE_LLM_LOG="$LLM_LOG" "$PYTHON" "$HERE/fake-llm.py" "$LLM_PORT" &
LLM_PID=$!
# The answer must come from this run's server, whose own log has it: a fake LLM of another run on the port answers too, but it has seen this
# test's prompts before and says so in its replies ("(Fassung 2)"), which makes this run's prompts longer (#108).
fake_llm_answers() {
  curl -fsS --max-time "$PROBE_TIME" -X POST -H 'Content-Type: application/json' -d '{}' "http://127.0.0.1:${LLM_PORT}/v1/chat/completions" \
    && grep -q ': answered 200' "$LLM_LOG"
}
wait_for fake_llm_answers || fail "this run's fake LLM server does not answer on port ${LLM_PORT} (another process on it? SMOKE_LLM_PORT sets another port)"
curl -fsS -b "$JAR" -H 'Content-Type: application/json' \
  -d "{\"name\":\"fake\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"apiKey\":\"smoke-key\",\"narrationModel\":\"fake-7b\"}" \
  "$URL/api/admin/providers" >"$WORK/provider.json"
PROVIDER_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/provider.json")"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER_ID}/test-stream?prompt=hello" | tee "$WORK/stream.txt"
grep -q 'event: delta' "$WORK/stream.txt" || fail "no tokens streamed"
grep -q 'Drachenh' "$WORK/stream.txt" || fail "streamed text missing"
grep -q 'event: usage' "$WORK/stream.txt" || fail "no usage event"
grep -q 'event: done' "$WORK/stream.txt" || fail "stream did not finish"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER_ID}/test-stream?prompt=fail" | tee "$WORK/stream-error.txt"
grep -q '"error":"provider_error"' "$WORK/stream-error.txt" || fail "error inside the stream not reported"

echo "== adventures: create, configure, invite, join, approve (new JSON types under AOT)"
JSON=(-H 'Content-Type: application/json')
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"title":"Die versunkene Krone","language":"de"}' "$URL/api/adventures" | tee "$WORK/adventure.json"
echo
grep -q '"state":"setup"' "$WORK/adventure.json" || fail "adventure not created in setup"
grep -q '"attributes":\["St' "$WORK/adventure.json" || fail "default German attributes missing"
ADVENTURE_ID="$(sed -E 's/^\{"id":([0-9]+).*/\1/' "$WORK/adventure.json")"
# Non-ASCII text goes through a file: on Windows, command-line arguments are re-encoded and break the UTF-8 JSON.
printf '{"title":"Die versunkene Krone","premise":"Ein Königreich steigt aus dem Meer.","providerId":%s,"deathMode":"deadly","attributes":["Kraft","Witz"],"attributeMin":-3,"attributeMax":4,"maxPlayers":3,"maxHp":10}' \
  "$PROVIDER_ID" >"$WORK/settings.json"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/settings.json" "$URL/api/adventures/${ADVENTURE_ID}" | tee "$WORK/configured.json"
echo
grep -q '"deathMode":"deadly"' "$WORK/configured.json" || fail "settings not saved"
grep -q 'Königreich' "$WORK/configured.json" || fail "non-ASCII premise not stored intact"
grep -q '"attributes":\["Kraft","Witz"\]' "$WORK/configured.json" || fail "attribute list not saved"
curl -fsS -b "$JAR" -X PATCH "${JSON[@]}" -d '{"genre":{"from":"","to":"Fantasy"},"maxHp":{"from":10,"to":10}}' "$URL/api/adventures/${ADVENTURE_ID}" \
  | grep_q '"genre":"Fantasy".*"attributes":\["Kraft","Witz"\]' || fail "a single setting was not saved, or others changed with it"
curl -sS -b "$JAR" -X PATCH "${JSON[@]}" -d '{"genre":{"from":"","to":"Horror"}}' "$URL/api/adventures/${ADVENTURE_ID}" \
  | grep_q '"error":"settings_changed","fields":\["genre"\]' || fail "a setting changed in the meantime was overwritten"
STATUS="$(curl -sS -o /dev/null -w '%{http_code}' -b "$JAR" -X PATCH "${JSON[@]}" -d '{"genre":null}' "$URL/api/adventures/${ADVENTURE_ID}")"
[ "$STATUS" = 400 ] || fail "a setting sent as a plain null answered $STATUS, not 400"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/invite-code" | tee "$WORK/invite.json"
echo
CODE="$(sed -E 's/.*"inviteCode":"([^"]+)".*/\1/' "$WORK/invite.json")"
PLAYER_JAR="$WORK/player-cookies.txt"
curl -fsS -c "$PLAYER_JAR" "${JSON[@]}" -d '{"username":"player","password":"smoke-test-password","uiLanguage":"en"}' \
  "$URL/api/auth/register" >"$WORK/player.json"
PLAYER_ID="$(sed -E 's/^\{"id":([0-9]+).*/\1/' "$WORK/player.json")"
curl -fsS -b "$JAR" -X POST "$URL/api/admin/users/${PLAYER_ID}/unlock" >/dev/null
curl -fsS -b "$PLAYER_JAR" "${JSON[@]}" -d "{\"code\":\"${CODE}\"}" "$URL/api/adventures/join" | tee "$WORK/join.json"
echo
grep -q '"status":"requested"' "$WORK/join.json" || fail "join request not created"
curl -fsS -b "$JAR" "$URL/api/adventures" | grep_q '"newestJoinRequestAt":"20' || fail "the host's list does not say when the join request came"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/join-requests/${PLAYER_ID}/approve" >/dev/null
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures" | grep_q '"needsCharacter":true' || fail "the player's list does not say that a character is needed"
curl -sS -b "$PLAYER_JAR" "${JSON[@]}" -d "{\"code\":\"${CODE}\"}" "$URL/api/adventures/join" | grep_q "\"error\":\"already_joined\",\"adventureId\":${ADVENTURE_ID}" || fail "asking again as a player does not name the adventure"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures" | tee "$WORK/list.json"
echo
grep -q '"role":"player"' "$WORK/list.json" || fail "approved player does not see the adventure"
curl -fsS -b "$JAR" "$URL/api/admin/adventures" | grep_q '"playerCount":1' || fail "admin adventure list wrong"
curl -fsS -b "$JAR" "$URL/api/admin/settings" | grep_q '"maxPlayersCeiling":6' || fail "max players ceiling missing"

echo "== characters: build, view, edit (new JSON types under AOT)"
printf '{"name":"Jörg","concept":"Verbannter Kartograf","appearance":"Tintenflecken","background":"Zeile eins\\nZeile zwei","attributes":[{"name":"Witz","value":4},{"name":"Kraft","value":-3}]}' \
  >"$WORK/character.json"
curl -fsS -b "$PLAYER_JAR" "${JSON[@]}" --data-binary "@$WORK/character.json" "$URL/api/adventures/${ADVENTURE_ID}/characters" | tee "$WORK/sheet.json"
echo
grep -q '"name":"Jörg"' "$WORK/sheet.json" || fail "character not created with its non-ASCII name"
grep -q '"attributes":\[{"name":"Kraft","value":-3},{"name":"Witz","value":4}\]' "$WORK/sheet.json" || fail "attribute values wrong"
grep -q '"hp":10,"maxHp":10' "$WORK/sheet.json" || fail "starting HP is not the adventure's max HP"
CHARACTER_ID="$(sed -E 's/^\{"id":([0-9]+).*/\1/' "$WORK/sheet.json")"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters" | tee "$WORK/characters.json"
echo
grep -q '"conditions":\[\],"inventory":\[\]' "$WORK/characters.json" || fail "host cannot view the character sheet"
printf '{"name":"Jörg der Kühne","concept":"Kartograf"}' >"$WORK/character-edit.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/character-edit.json" \
  "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}" | grep_q 'Jörg der Kühne' || fail "character edit not saved"
grep -q '"attributesNeedUpdating":false' "$WORK/sheet.json" || fail "attribute flag missing"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"attributes":[{"name":"Kraft","value":1},{"name":"Witz","value":2}]}' \
  "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}/attributes" | grep_q '"value":1},{"name":"Witz","value":2}' \
  || fail "attribute values not re-set"

echo "== adventure stream: OOC chat over SSE, replayed after Last-Event-ID (new SSE + JSON path under AOT)"
FEED="$WORK/feed.txt"
command curl -sS -N --max-time 5 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events" >"$FEED" &
FEED_PID=$!
wait_for grep -q 'event: ping' "$FEED" || fail "adventure stream did not open"
printf '{"text":"Hallo Gruppe, sch\xc3\xb6n hier! first-ooc"}' >"$WORK/ooc1.json"
curl -fsS -b "$JAR" "${JSON[@]}" --data-binary "@$WORK/ooc1.json" "$URL/api/adventures/${ADVENTURE_ID}/ooc" | tee "$WORK/ooc1-posted.json"
echo
FIRST_ID="$(sed -E 's/.*"eventId":([0-9]+).*/\1/' "$WORK/ooc1-posted.json")"
wait_for grep -q 'first-ooc' "$FEED" || { cat "$FEED" >&2; fail "OOC message did not reach the open stream"; }
wait "$FEED_PID" || true
cat "$FEED"
grep -q 'event: ooc' "$FEED" || fail "no ooc event on the stream"
grep -q 'retry: 2000' "$FEED" || fail "no SSE retry field"
grep -q "id: ${FIRST_ID}" "$FEED" || fail "ooc event without its id"
grep -q '"author":"smoke"' "$FEED" || fail "ooc author missing"
curl -fsS -b "$PLAYER_JAR" "${JSON[@]}" -d '{"text":"second-ooc"}' "$URL/api/adventures/${ADVENTURE_ID}/ooc" >/dev/null
curl -sS -N --max-time 2 -b "$PLAYER_JAR" -H "Last-Event-ID: ${FIRST_ID}" "$URL/api/adventures/${ADVENTURE_ID}/events" >"$WORK/replay.txt" || true
cat "$WORK/replay.txt"
grep -q 'second-ooc' "$WORK/replay.txt" || fail "replay after Last-Event-ID missed a message"
if grep -q 'first-ooc' "$WORK/replay.txt"; then fail "replay after Last-Event-ID repeated an older message"; fi
OUTSIDER="$(curl -s -o /dev/null -w '%{http_code}' "$URL/api/adventures/${ADVENTURE_ID}/events")"
[[ "$OUTSIDER" == "401" ]] || fail "anonymous stream request returned $OUTSIDER instead of 401"

echo "== starting the adventure: campaign bible, then the opening streamed over SSE (new SSE + JSON path under AOT)"
STORY="$WORK/story.txt"
command curl -sS -N --max-time 20 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${FIRST_ID}" >"$STORY" &
STORY_PID=$!
wait_for grep -q 'event: ping' "$STORY" || fail "adventure stream did not open for the start"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/start" | tee "$WORK/started.json"
echo
grep -q '"state":"active"' "$WORK/started.json" || fail "adventure did not become active"
for _ in $(seq 1 100); do grep -q 'event: dm_turn$' "$STORY" && break; sleep 0.2; done
kill "$STORY_PID" 2>/dev/null || true
wait "$STORY_PID" 2>/dev/null || true
cat "$STORY"
grep -q 'event: adventure_state' "$STORY" || fail "no adventure_state event on the stream"
grep -q 'event: dm_turn_delta' "$STORY" || fail "the opening was not streamed token by token"
grep -q 'event: dm_turn$' "$STORY" || fail "the finished opening did not arrive"
grep -q 'Drachenh' "$STORY" || fail "the opening's text is missing"
# Feed payloads escape non-ASCII characters, so look for an ASCII part of the fake bible.
if grep -q 'unter dem versunkenen' "$STORY"; then fail "the campaign bible reached a player"; fi
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/bible" | grep_q 'Der König lebt' || fail "the host cannot read the campaign bible"
BIBLE_STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/bible")"
[[ "$BIBLE_STATUS" == "403" ]] || fail "a player got the campaign bible ($BIBLE_STATUS)"

echo "== player phase: an action starts round 1's DM turn, the host forces round 2's (new JSON + SSE path under AOT)"
curl -fsS -b "$JAR" "$URL/api/admin/settings" | grep_q '"actionMaxLength":20000' || fail "action cap setting missing"
LAST_ID="$(sed -nE 's/^id: ([0-9]+)/\1/p' "$STORY" | tail -n 1 | tr -d '\r')"
ROUNDS="$WORK/rounds.txt"
command curl -sS -N --max-time 30 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${LAST_ID}" >"$ROUNDS" &
ROUNDS_PID=$!
wait_for grep -q 'event: ping' "$ROUNDS" || fail "adventure stream did not open for the rounds"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":1,"phase":"players"' || fail "round 1 is not open"
# The adventure list's badges (#28): the player's turn; the host (no character yet) has nothing waiting and sees the opening's edit window.
ITEM="{\"id\":${ADVENTURE_ID},[^{}]*"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures" | tee "$WORK/list-player.json"
echo
grep -q "${ITEM}\"yourTurn\":true,\"turn\":{\"round\":0,\"attempt\":1}" "$WORK/list-player.json" || fail "the player's list shows no 'your turn'"
if grep -q '"needs"\|"editWindow"' "$WORK/list-player.json"; then fail "a player's list shows what needs the host"; fi
curl -fsS -b "$JAR" "$URL/api/adventures" | tee "$WORK/list-host.json"
echo
grep -q "${ITEM}\"yourTurn\":false,\"needs\":\[\],\"editWindow\":true" "$WORK/list-host.json" || fail "the host's list badges are wrong in round 1"
printf '{"round":1,"text":"J\xc3\xb6rg betritt die H\xc3\xb6hle. smoke-action"}' >"$WORK/action.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action.json" "$URL/api/adventures/${ADVENTURE_ID}/action" | tee "$WORK/acted.json"
echo
grep -q 'smoke-action' "$WORK/acted.json" || fail "the author does not see their action"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":2,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":2,"phase":"players"' || fail "round 2 did not open"
# The host ends chapter 1 with round 1, whose DM turn is in its edit window; a player may not (#21). Forcing round 2's DM turn makes round 1
# final, and the chapter closes once round 1 is archived (checked with the memory below).
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/chapter/end")"
[[ "$STATUS" == "403" ]] || fail "a player's end chapter returned $STATUS instead of 403"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/chapter/end" | grep_q '^{"number":1,"fromRound":0,"rounds":2,"endsWith":1,"fallbackRounds":10,"canEnd":true}$' \
  || fail "the host could not end the chapter with round 1"
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"round":2}' "$URL/api/adventures/${ADVENTURE_ID}/turn" | grep_q '"phase":"writing"' || fail "the host could not force round 2's DM turn"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":3,"phase":"players"' && break; sleep 0.2; done
sleep 0.5
kill "$ROUNDS_PID" 2>/dev/null || true
wait "$ROUNDS_PID" 2>/dev/null || true
cat "$ROUNDS"
grep -q 'event: action_submitted' "$ROUNDS" || fail "no action_submitted event"
grep -q 'event: dm_turn_started' "$ROUNDS" || fail "no dm_turn_started event"
grep -q 'smoke-action' "$ROUNDS" || fail "the round's action was not revealed when its DM turn started"
grep -q '"holdingBack":true' "$ROUNDS" || fail "a character without an action was not holding back in round 2"
grep -q '"round":1,"attempt":1,"text":"Der Boden' "$ROUNDS" || fail "round 1's DM turn did not arrive"
grep -q '"round":2,"attempt":1,"text":"Der Boden' "$ROUNDS" || fail "round 2's DM turn did not arrive"
grep -q 'event: dm_turn_delta' "$ROUNDS" || fail "the DM turns were not streamed"

echo "== Codex: a player reads the public memory without anything DM-only, the host edits the dragon's card, pinned (#22, new JSON types under AOT)"
# The memory is written in the background (turn-final jobs, retried after a failure), so a step that reads it waits for what it reads.
# A probe in a wait passes its own short bound (memory --max-time "$PROBE_TIME"), so a stalled request fails the wait, not the test at once.
memory() { curl -fsS -b "$JAR" "$@" "$URL/api/admin/adventures/${ADVENTURE_ID}/memory"; }
memory_has() { memory --max-time "$PROBE_TIME" | grep_q "$1"; }
wait_for memory_has '"name":"Drache"' || fail "round 0's Archivist did not make the dragon's card"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/codex" >"$WORK/codex-player.json" || fail "the player could not read the Codex"
"$PYTHON" - "$WORK/codex-player.json" <<'PY' || fail "the player's Codex is wrong"
import json, sys
text = open(sys.argv[1], encoding="utf-8").read()
codex = json.loads(text)
assert codex["secrets"] is False and codex["host"] is False and codex["canEdit"] is False, codex
cards = {c["name"]: c for c in codex["cards"]}
assert cards["Drache"]["description"] == "Ein alter Drache, der in der Höhle schläft." and cards["Drache"]["visibility"] == "public", cards
assert all("id" not in c for c in codex["cards"]), codex["cards"]
# The dragon's notes and the facts about it are DM-only: never in a player's Codex.
assert "dm_only" not in text and "regt sich" not in text and "schon bemerkt" not in text, text
assert len(codex["characters"]) == 1 and codex["characters"][0]["name"].startswith("Jörg"), codex["characters"]
print("player codex ok")
PY
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/codex?secrets=true")"
[[ "$STATUS" == "403" ]] || fail "a player's request for the Codex's secrets returned $STATUS instead of 403"
# Players get no card ids (their gaps would count the secret cards); the host's view has them.
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/codex" >"$WORK/codex-host.json" || fail "the host could not read the Codex"
DRAGON_ID="$("$PYTHON" -c 'import json, sys; print(next(c["id"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["cards"] if c["name"] == "Drache"))' "$WORK/codex-host.json")"
# An edit names the version of the card it was made from (a card changed since is refused, card_changed).
DRAGON_VERSION="$("$PYTHON" -c 'import json, sys; print(next(c["version"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["cards"] if c["name"] == "Drache"))' "$WORK/codex-host.json")"
printf '{"name":"Drache","kind":"npc","aliases":["der Drache","Drachen"],"description":"Ein alter Drache, vom Host festgelegt.","visibility":"public","status":"active","version":%s}' "$DRAGON_VERSION" >"$WORK/dragon.json"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/dragon.json" "$URL/api/adventures/${ADVENTURE_ID}/codex/cards/${DRAGON_ID}")"
[[ "$STATUS" == "403" ]] || fail "a player's Codex edit returned $STATUS instead of 403"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/dragon.json" "$URL/api/adventures/${ADVENTURE_ID}/codex/cards/${DRAGON_ID}" \
  | grep_q '"pinned":\["name","kind","aliases","description","visibility","status"\]' || fail "the host's edit of the dragon's card is not pinned"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/codex?secrets=true" | grep_q '"secrets":true.*"visibility":"dm_only"' \
  || fail "the host's view of the Codex's secrets shows nothing DM-only"
echo "== call log: the admin reads the adventure's LLM calls with prompt and reply; players cannot (#16, new JSON types under AOT)"
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" | grep_q '"round":2' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" | tee "$WORK/calls.json"
echo
grep -q '"purpose":"bible"' "$WORK/calls.json" || fail "the campaign bible's call is not in the call log"
grep -q '"purpose":"opening"' "$WORK/calls.json" || fail "the opening's call is not in the call log"
grep -q '"purpose":"dm_turn","providerId":[0-9]*,"providerName":"fake","requestedModel":"fake-7b","answeringModel":"fake-7b","modelSubstituted":false,"round":2' "$WORK/calls.json" \
  || fail "round 2's DM turn is not in the call log with its models"
# At least 4 calls: their number depends on the background work done by now (a failed and retried Archivist or chapter close counts too).
grep -qE '"usage":\{"calls":([4-9]|[1-9][0-9]+),"promptTokens":[0-9]+' "$WORK/calls.json" || fail "the adventure's token totals are missing"
# The newest DM turn's call (an Archivist pass gives way to the turn, so its call may be newer still, #17).
CALL_ID="$("$PYTHON" -c 'import json, sys; print(next(c["id"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["calls"] if c["purpose"] == "dm_turn"))' "$WORK/calls.json")"
curl -fsS -b "$JAR" "$URL/api/admin/calls/${CALL_ID}" | tee "$WORK/call.json"
echo
grep -q '"messages":\[{"role":"system"' "$WORK/call.json" || fail "the call's prompt is not stored"
grep -q '"response":"Der Boden' "$WORK/call.json" || fail "the call's reply is not stored"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls")"
[[ "$STATUS" == "403" ]] || fail "a player's call log request returned $STATUS instead of 403"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"callLogRetentionDays":14}' "$URL/api/admin/settings" | grep_q '"callLogRetentionDays":14' \
  || fail "the call log's retention was not saved"
curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"purpose":"provider_test"' || fail "the provider tests are not in the call log"

echo "== usage: the host reads the adventure's token totals, admins per adventure and per provider; players cannot (#29, new JSON types under AOT)"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/usage" | tee "$WORK/usage.json"
echo
grep -qE '^\{"calls":([4-9]|[1-9][0-9]+),"promptTokens":[1-9][0-9]*,"completionTokens":[1-9][0-9]*,"reasoningTokens":[0-9]+,"estimatedCalls":[0-9]+,"totalTokens":[1-9][0-9]*\}$' "$WORK/usage.json" \
  || fail "the host's token totals are missing"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/usage")"
[[ "$STATUS" == "403" ]] || fail "a player's usage request returned $STATUS instead of 403"
curl -fsS -b "$JAR" "$URL/api/admin/adventures" | grep_q -E '"usage":\{"calls":([4-9]|[1-9][0-9]+),"promptTokens":[1-9]' || fail "the admin's adventure list has no token totals"
curl -fsS -b "$JAR" "$URL/api/admin/usage" | tee "$WORK/provider-usage.json"
echo
grep -q '"retentionDays":14,"since":"[^"]*","providers":\[{"providerId":[0-9]*,"providerName":"fake","nameStatus":"current","usage":{"calls":[1-9]' "$WORK/provider-usage.json" \
  || fail "the token totals per provider are missing"

echo "== JSON chat: the structured-output test walks the fallback chain (json_schema, json_object refused, prompt + tolerant parse; new JSON types under AOT)"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/providers/${PROVIDER_ID}/test-json" | tee "$WORK/json-schema.json"
echo
grep -q '"mode":"json_schema"' "$WORK/json-schema.json" || fail "the JSON chat did not use json_schema"
grep -q '"reply":{"greeting":"[^"]*","mood":"[a-z]*","roll":[0-9]*}' "$WORK/json-schema.json" || fail "the JSON reply was not read"
# The fake LLM refuses json_schema for a model named "no-schema", and json_object always (as LM Studio does).
curl -fsS -b "$JAR" "${JSON[@]}" \
  -d "{\"name\":\"fake-text\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"narrationModel\":\"wrong-model\",\"utilityModel\":\"fake-no-schema\"}" \
  "$URL/api/admin/providers" >"$WORK/provider2.json"
PROVIDER2_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/provider2.json")"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/providers/${PROVIDER2_ID}/test-json" | tee "$WORK/json-prompt.json"
echo
grep -q '"mode":"prompt"' "$WORK/json-prompt.json" || fail "the JSON chat did not fall back to the prompt mode"
grep -q '"roll":1' "$WORK/json-prompt.json" || fail "the fenced JSON reply was not read"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER2_ID}/test-stream?prompt=hello" | tee "$WORK/substituted.txt"
grep -q '"model":"fake-loaded-model","requestedModel":"wrong-model"' "$WORK/substituted.txt" || fail "the model substitution was not reported"
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"outcome":"json_mode_unsupported"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"jsonMode":"json_object".*"outcome":"json_mode_unsupported"' \
  || fail "the refused JSON mode is not in the call log"

echo "== token cap: a model that refuses max_tokens gets max_completion_tokens, streamed and in the JSON chat (#82, the error's new field under AOT)"
curl -fsS -b "$JAR" "${JSON[@]}" \
  -d "{\"name\":\"fake-cap\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"narrationModel\":\"fake-no-max-tokens\",\"utilityModel\":\"fake-no-max-tokens-2\"}" \
  "$URL/api/admin/providers" >"$WORK/provider3.json"
PROVIDER3_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/provider3.json")"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER3_ID}/test-stream?prompt=hello" >"$WORK/cap-stream.txt"
grep -q '^event: done' "$WORK/cap-stream.txt" || fail "the streamed call was not repeated with max_completion_tokens"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/providers/${PROVIDER3_ID}/test-json" | tee "$WORK/cap-json.json"
echo
grep -q '"mode":"json_schema"' "$WORK/cap-json.json" || fail "the JSON chat was not repeated with max_completion_tokens in its mode"
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"jsonMode":"json_schema".*"outcome":"token_cap_unsupported"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"jsonMode":"json_schema".*"outcome":"token_cap_unsupported"' \
  || fail "the refused max_tokens is not in the call log"

echo "== schema bounds: a model that refuses minimum, maximum and maxItems gets the schema without them, as strict json_schema (#86)"
curl -fsS -b "$JAR" "${JSON[@]}" \
  -d "{\"name\":\"fake-bounds\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"narrationModel\":\"fake-no-bounds\"}" \
  "$URL/api/admin/providers" >"$WORK/provider4.json"
PROVIDER4_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/provider4.json")"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/providers/${PROVIDER4_ID}/test-json" | tee "$WORK/bounds-json.json"
echo
grep -q '"mode":"json_schema"' "$WORK/bounds-json.json" || fail "the JSON chat was not repeated without the schema's bounds in its mode"
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"jsonMode":"json_schema".*"outcome":"schema_bounds_unsupported"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/admin/calls" | grep_q '"jsonMode":"json_schema".*"outcome":"schema_bounds_unsupported"' \
  || fail "the refused schema bounds are not in the call log"

echo "== condensed actions: a long action is condensed by the utility model and the DM turn reads it (#23, new JSON paths under AOT)"
LAST_ID="$(sed -nE 's/^id: ([0-9]+)/\1/p' "$ROUNDS" | tail -n 1 | tr -d '\r')"
CONDENSED="$WORK/condensed.txt"
command curl -sS -N --max-time 30 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${LAST_ID}" >"$CONDENSED" &
CONDENSED_PID=$!
wait_for grep -q 'event: ping' "$CONDENSED" || fail "adventure stream did not open for condensing"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" >"$WORK/round3.json"
READ_LIMIT="$(sed -nE 's/.*"actionReadLimit":([0-9]+).*/\1/p' "$WORK/round3.json")"
[[ -n "$READ_LIMIT" ]] || { cat "$WORK/round3.json" >&2; fail "round 3 reports no read limit"; }
"$PYTHON" - "$READ_LIMIT" "$WORK/long-action.json" <<'PY'
import json, sys
limit = int(sys.argv[1])
# Longer than the read limit, and too long to fit the prompt whole even though Jörg acts alone (the cap is 20,000).
text = "Jörg klettert smoke-long-action " + "weiter und weiter " * 1080
assert limit < len(text) < 20000
open(sys.argv[2], "w", encoding="utf-8").write(json.dumps({"round": 3, "text": text}))
PY
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/long-action.json" "$URL/api/adventures/${ADVENTURE_ID}/action" | tee "$WORK/long-acted.json"
echo
grep -q '"condensed":{"state":"pending"}' "$WORK/long-acted.json" || fail "the long action is not being condensed"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":4,"phase":"players"' && break; sleep 0.2; done
sleep 0.5
kill "$CONDENSED_PID" 2>/dev/null || true
wait "$CONDENSED_PID" 2>/dev/null || true
cat "$CONDENSED"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/rounds/3/condensed" | tee "$WORK/condensed.json"
echo
grep -q '"state":"done","text":"condensed-by-fake-llm' "$WORK/condensed.json" || fail "the condensed version is not on record"
grep -q '"condensed":true' "$CONDENSED" || fail "the revealed action is not marked as condensed"
grep -q 'smoke-long-action' "$CONDENSED" || fail "the story does not show the full action"
if grep -q 'condensed-by-fake-llm' "$CONDENSED"; then fail "the condensed version reached the feed"; fi
grep -q '"round":3,"attempt":1,"text":"Der Boden.*read-condensed' "$CONDENSED" || fail "round 3's DM turn did not read the condensed version"

echo "== edit window: the host regenerates and edits round 3's DM turn, round 4's first action makes it final (#10, new JSON + SSE paths under AOT)"
LAST_ID="$(sed -nE 's/^id: ([0-9]+)/\1/p' "$CONDENSED" | tail -n 1 | tr -d '\r')"
WINDOW="$WORK/window.txt"
command curl -sS -N --max-time 30 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${LAST_ID}" >"$WINDOW" &
WINDOW_PID=$!
wait_for grep -q 'event: ping' "$WINDOW" || fail "adventure stream did not open for the edit window"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"editWindow":{"round":3,"attempt":1,"kind":"generated"}' \
  || fail "round 3's DM turn is not in its edit window"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "${JSON[@]}" -d '{"round":3}' "$URL/api/adventures/${ADVENTURE_ID}/turn/regenerate")"
[[ "$STATUS" == "403" ]] || fail "a player's regenerate returned $STATUS instead of 403"
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"round":3}' "$URL/api/adventures/${ADVENTURE_ID}/turn/regenerate" | grep_q '"phase":"regenerating"' \
  || fail "the host could not regenerate round 3's DM turn"
wait_regenerated() { grep -q '"round":3,"attempt":2,.*"kind":"regenerated"' "$WINDOW"; }
for _ in $(seq 1 100); do wait_regenerated && break; sleep 0.2; done
wait_regenerated || { cat "$WINDOW" >&2; fail "the regenerated turn did not arrive in time"; }
# An edit names the version it was made from: the regenerated attempt 2. One made from attempt 1 is refused.
curl -s -b "$JAR" -X PUT "${JSON[@]}" -d '{"round":3,"attempt":1,"text":"stale"}' "$URL/api/adventures/${ADVENTURE_ID}/turn" \
  | grep_q '"error":"dm_turn_changed"' || fail "an edit of a superseded version was not refused"
printf '{"round":3,"attempt":2,"text":"Smoke-edit: Der Drache *schl\xc3\xa4ft*."}' >"$WORK/edit.json"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/edit.json" "$URL/api/adventures/${ADVENTURE_ID}/turn" \
  | grep_q '"editWindow":{"round":3,"attempt":3,"kind":"edited"}' || fail "the host could not edit round 3's DM turn"
printf '{"round":4,"text":"J\xc3\xb6rg weckt den Drachen. smoke-final"}' >"$WORK/action4.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action4.json" "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 4's first action was refused"
curl -s -b "$JAR" "${JSON[@]}" -d '{"round":3}' "$URL/api/adventures/${ADVENTURE_ID}/turn/regenerate" | grep_q '"error":"dm_turn_final"' \
  || fail "a final DM turn could still be regenerated"
for _ in $(seq 1 50); do grep -q 'event: dm_turn_final' "$WINDOW" && break; sleep 0.2; done
grep -q 'event: dm_turn_final' "$WINDOW" || { cat "$WINDOW" >&2; fail "no dm_turn_final event arrived in time"; }
sleep 0.5
kill "$WINDOW_PID" 2>/dev/null || true
wait "$WINDOW_PID" 2>/dev/null || true
cat "$WINDOW"
grep -q 'event: dm_turn_regenerating' "$WINDOW" || fail "no dm_turn_regenerating event"
grep -q '"round":3,"attempt":2,"text":"Der Boden.*read-condensed (Fassung 2)' "$WINDOW" || fail "the regenerated turn did not stream to the player"
grep -q '"round":3,"attempt":3,"text":"Smoke-edit: Der Drache.*"kind":"edited"' "$WINDOW" || fail "the edited turn did not reach the player"
grep -q '"round":3,"attempt":3,' <(grep -A2 'event: dm_turn_final' "$WINDOW") || fail "round 3's edited turn did not become final"

echo "== story slices: rounds and OOC chat read from the feed, a stream going on after them, and how far the reader is (ADR-0032, new JSON types under AOT)"
story() { curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/$1"; }
story 'story?before=4&count=1' | tee "$WORK/slice.json"
echo
grep -q '^{"firstRound":3,"lastRound":3,' "$WORK/slice.json" || fail "the slice before round 4 is not round 3"
grep -q '"type":"dm_turn_started","data":{"roundId":[0-9]*,"round":3,' "$WORK/slice.json" || fail "round 3's slice has no revealed actions"
grep -q '"type":"dm_turn","data":{"roundId":[0-9]*,"round":3,"attempt":3,"text":"Smoke-edit' "$WORK/slice.json" || fail "round 3's slice lacks the edited turn"
if grep -q '"type":"dm_turn","data":{"roundId":[0-9]*,"round":3,"attempt":[12],' "$WORK/slice.json"; then fail "round 3's slice has a superseded turn"; fi
story 'story?chapterOf=0' | grep_q '"chapters":\[{"number":1,"firstRound":0,' || fail "the chapter of the opening cannot be read"
story 'story?last=3' >"$WORK/last.json"
grep -q '"ooc":{"messages":\[.*first-ooc.*second-ooc.*\],"more":false}' "$WORK/last.json" || { cat "$WORK/last.json" >&2; fail "the last rounds come without the OOC chat"; }
grep -qE '"through":[1-9][0-9]*' "$WORK/last.json" || fail "the slice does not say where the stream goes on"
story "ooc?before=$((FIRST_ID + 1))" | grep_q '^{"messages":\[{"id":'"${FIRST_ID}"',.*first-ooc.*\],"more":false}$' || fail "older OOC messages cannot be read"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' "$URL/api/adventures/${ADVENTURE_ID}/story?last=3")"
[[ "$STATUS" == "401" ]] || fail "an anonymous story request returned $STATUS instead of 401"
# The reading position (#146): the player has read the opening and then round 3's first version, the host nothing.
READ_URL="$URL/api/adventures/${ADVENTURE_ID}/read"
if grep -q '"read":' "$WORK/last.json"; then fail "a reader nothing is known of has a reading position"; fi
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":0,"attempt":1,"from":0}' "$READ_URL" | grep_q '^{"round":0,"attempt":1}$' || fail "the reading position was not stored"
# Rounds 1 and 2 were not on the page, then round 1 was read.
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":3,"attempt":1,"from":3}' "$READ_URL" | grep_q '^{"round":3,"attempt":1,"gap":{"first":1,"last":2}}$' || fail "the skipped rounds are no gap"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"caughtUp":1}' "$READ_URL" | grep_q '"gap":{"first":2,"last":2}' || fail "the gap was not closed from its start"
story 'story?last=1&unread=10' | grep_q '"read":{"round":3,"attempt":1,"firstUnread":3,"gap":{"first":2,"last":2}}' || fail "round 3 was edited since, but is not unread"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":3,"attempt":3,"from":3,"dismissed":2}' "$READ_URL" | grep_q '^{"round":3,"attempt":3}$' || fail "the reading position did not move, or the gap was not given up"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":1,"attempt":1,"from":0}' "$READ_URL" | grep_q '^{"round":3,"attempt":3}$' || fail "the reading position moved back"
curl -sS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":99,"attempt":1,"from":99}' "$READ_URL" | grep_q '"error":"invalid_round"' || fail "a round there is not could be read"
if curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/story?last=3&unread=10" | grep_q '"read":'; then fail "the host gets a player's reading position"; fi

echo "== DM failures: a turn failing once is retried by itself, one failing twice waits for the host's Retry (#11, new SSE event under AOT)"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":5,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":5,"phase":"players"' || fail "round 5 did not open"
LAST_ID="$(sed -nE 's/^id: ([0-9]+)/\1/p' "$WINDOW" | tail -n 1 | tr -d '\r')"
RETRY="$WORK/retry.txt"
command curl -sS -N --max-time 40 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${LAST_ID}" >"$RETRY" &
RETRY_PID=$!
wait_for grep -q 'event: ping' "$RETRY" || fail "adventure stream did not open for the retries"
# The fake LLM fails a prompt holding "fail-once" the first time only, one holding "fail-twice" the first two times.
printf '{"round":5,"text":"J\xc3\xb6rg stolpert. fail-once"}' >"$WORK/action5.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action5.json" "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 5's action was refused"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":6,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":6,"phase":"players"' \
  || fail "round 5's DM turn was not written on its automatic retry"
printf '{"round":6,"text":"J\xc3\xb6rg z\xc3\xb6gert. fail-twice"}' >"$WORK/action6.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action6.json" "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 6's action was refused"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":6,"phase":"failed"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":6,"phase":"failed","error":"provider_error"' \
  || fail "round 6 did not fail after its automatic retry"
curl -fsS -b "$JAR" "$URL/api/adventures" | grep_q "${ITEM}\"needs\":\[\"retry\"\]" || fail "the host's list does not ask for a Retry (#28)"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures" | grep_q "${ITEM}\"yourTurn\":false,\"turn\"" || fail "the player's list shows a turn while the DM is lost in thought"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "${JSON[@]}" -d '{"round":6}' "$URL/api/adventures/${ADVENTURE_ID}/turn")"
[[ "$STATUS" == "403" ]] || fail "a player's Retry returned $STATUS instead of 403"
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"round":6}' "$URL/api/adventures/${ADVENTURE_ID}/turn" | grep_q '"phase":"writing"' \
  || fail "the host could not retry round 6's DM turn"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":7,"phase":"players"' && break; sleep 0.2; done
sleep 0.5
kill "$RETRY_PID" 2>/dev/null || true
wait "$RETRY_PID" 2>/dev/null || true
cat "$RETRY"
grep -q '"round":5,"attempt":2,"failedAttempt":1,"error":"provider_error"' <(grep -A2 'event: dm_turn_retrying' "$RETRY") \
  || fail "round 5's automatic retry was not announced"
grep -q '"round":5,"attempt":2,"text":"Der Boden.*"autoRetry":true' "$RETRY" || fail "round 5's DM turn did not arrive from its retry"
grep -q '"round":6,"attempt":2,"error":"provider_error"' <(grep -A2 'event: dm_turn_failed' "$RETRY") || fail "round 6's second failure did not arrive"
grep -q '"round":6,"attempt":3,"text":"Der Boden' "$RETRY" || fail "round 6's DM turn did not arrive after the host's Retry"

echo "== mechanical tags and dice: tags hidden on the stream and applied at final, a check rolled by the server (#13, new JSON paths under AOT)"
LAST_ID="$(sed -nE 's/^id: ([0-9]+)/\1/p' "$RETRY" | tail -n 1 | tr -d '\r')"
TAGS="$WORK/tags.txt"
command curl -sS -N --max-time 40 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events?after=${LAST_ID}" >"$TAGS" &
TAGS_PID=$!
wait_for grep -q 'event: ping' "$TAGS" || fail "adventure stream did not open for the mechanics"
# The fake LLM ends a turn with tag lines for markers in the round's actions, streamed word by word (so each tag is split across deltas).
printf '{"round":7,"text":"J\xc3\xb6rg sucht. tag-hp-3 tag-item-Seil tag-check-Witz-12"}' >"$WORK/action7.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action7.json" "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 7's action was refused"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":8,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | tee "$WORK/round8.json"
echo
grep -q '"myChecks":\[{"id":"[0-9]*-0","index":0,"attribute":"Witz","difficulty":12}\]' "$WORK/round8.json" || fail "the player has no Roll for the check request"
CHECK_ID="$(sed -E 's/.*"myChecks":\[\{"id":"([0-9]+-0)".*/\1/' "$WORK/round8.json")"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"mechanics":"\[\[hp: J' || fail "the host does not see the open turn's tags"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}" | grep_q '"hp":10,"maxHp":10' \
  || fail "a tag applied before the turn was final"
curl -fsS -b "$PLAYER_JAR" "${JSON[@]}" -d "{\"round\":8,\"check\":\"${CHECK_ID}\"}" "$URL/api/adventures/${ADVENTURE_ID}/roll" | tee "$WORK/rolled.json"
echo
"$PYTHON" - "$WORK/rolled.json" <<'PY' || fail "the server's roll is wrong"
import json, sys
roll = json.load(open(sys.argv[1], encoding="utf-8"))["myChecks"][0]["roll"]
assert 1 <= roll["die"] <= 20 and roll["modifier"] == 2 and roll["total"] == roll["die"] + 2 and roll["success"] == (roll["total"] >= 12), roll
print("roll ok", roll)
PY
curl -s -b "$PLAYER_JAR" "${JSON[@]}" -d "{\"round\":8,\"check\":\"${CHECK_ID}\"}" "$URL/api/adventures/${ADVENTURE_ID}/roll" | grep_q '"error":"already_rolled"' \
  || fail "a check could be rolled twice"
# Rolling closed round 7's edit window: its mechanics apply.
for _ in $(seq 1 50); do grep -q 'event: mechanics_applied' "$TAGS" && break; sleep 0.2; done
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}" | tee "$WORK/sheet-final.json"
echo
grep -q '"hp":7,"maxHp":10,"conditions":\[\],"inventory":\["Seil"\]' "$WORK/sheet-final.json" || fail "round 7's tags did not apply at final"
printf '{"round":8,"text":"J\xc3\xb6rg klettert. tag-broken"}' >"$WORK/action8.json"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" --data-binary "@$WORK/action8.json" "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 8's action was refused"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":9,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"mechanics":"\[\[hp: J[^"]*| -1\]\]"' \
  || fail "the broken tag was not extracted by the utility model"
sleep 0.5
kill "$TAGS_PID" 2>/dev/null || true
wait "$TAGS_PID" 2>/dev/null || true
cat "$TAGS"
grep -q 'event: dm_turn_delta' "$TAGS" || fail "round 7's DM turn was not streamed"
if grep -q '\[\[\|\]\]\|hp: J' "$TAGS"; then fail "a mechanical tag (or part of one) reached a player's stream"; fi
grep -q '"round":7,"attempt":1,"text":"Der Boden[^"]*Was tut ihr?","at"' "$TAGS" || fail "round 7's stored turn is not its narration alone"
grep -q '"checks":\[{"characterId":[0-9]*,"characterName":"J[^"]*","attribute":"Witz","difficulty":12,"roll":{"die":' "$TAGS" \
  || fail "the roll was not revealed when round 8's DM turn started"
grep -q '"round":8,"attempt":1,"text":"Der Boden.*read-roll' "$TAGS" || fail "round 8's DM turn did not read the roll"

echo "== turn deadline: the host sets one, it counts down in the round's view, it starts a DM turn once someone acted, and waits for the first action when nobody did (#12, new JSON paths under AOT)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"seconds":3600}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline")"
[[ "$STATUS" == "403" ]] || fail "a player's turn deadline returned $STATUS instead of 403"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X PUT "${JSON[@]}" -d '{"seconds":1}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline")"
[[ "$STATUS" == "400" ]] || fail "a turn deadline below the minimum returned $STATUS instead of 400"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X PUT "${JSON[@]}" -d '{}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline")"
[[ "$STATUS" == "400" ]] || fail "a turn deadline without seconds returned $STATUS instead of 400"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"seconds":3600}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline" | grep_q '"turnDeadlineSeconds":3600' \
  || fail "the host could not set the turn deadline"
curl -fsS -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":9,"phase":"players".*"deadline":{"at":"[^"]*","remainingMs":[0-9]*,"state":"running"}' \
  || fail "the round's view does not show the turn deadline"
# The host plays too from now on, so the player's action alone does not start round 9's DM turn; its deadline does.
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"name":"Wache","attributes":[{"name":"Kraft","value":1},{"name":"Witz","value":0}]}' \
  "$URL/api/adventures/${ADVENTURE_ID}/characters" >/dev/null || fail "the host could not build a character mid-adventure"
curl -fsS -b "$PLAYER_JAR" -X PUT "${JSON[@]}" -d '{"round":9,"text":"Joerg wartet. deadline-action"}' "$URL/api/adventures/${ADVENTURE_ID}/action" \
  | grep_q '"phase":"players"' || fail "round 9's action was refused or started the turn"
# Shortened mid-phase to 2 seconds: round 9's phase opened earlier, so its DM turn starts (at once, or within 2 seconds).
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"seconds":2}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline" >/dev/null || fail "the host could not shorten the turn deadline"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":10,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":10,"phase":"players"' || fail "the turn deadline did not start round 9's DM turn"
# Round 10: nobody acts, so its deadline passes without a turn; the host is told, and the round waits for the first action.
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"state":"waiting"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":10,"phase":"players".*"state":"waiting"' \
  || fail "round 10's passed deadline does not wait for the first action"
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/adventures" | grep_q '"deadline_waiting"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures" | grep_q "${ITEM}\"yourTurn\":true,\"needs\":\[\"deadline_waiting\"\]" \
  || fail "the host's list does not show the deadline waiting for the first action (#28)"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"seconds":null}' "$URL/api/adventures/${ADVENTURE_ID}/turn-deadline" | grep -qv '"turnDeadlineSeconds"' \
  || fail "the host could not clear the turn deadline"
curl -sS -N --max-time 3 -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/events" >"$WORK/deadline.txt" || true
grep -q '"round":9,"attempt":1,"forced":true,.*deadline-action.*"deadline":true' "$WORK/deadline.txt" || fail "round 9's DM turn was not started by its deadline"
grep -q 'event: turn_deadline$' "$WORK/deadline.txt" || fail "the turn deadline's changes are not in the feed"
grep -q 'event: turn_deadline_passed' "$WORK/deadline.txt" || fail "the host was not told that round 10's deadline passed with nobody acting"
if grep -q '"round":10,"attempt"' "$WORK/deadline.txt"; then fail "round 10's DM turn started although nobody acted"; fi

echo "== leaving, kicking and joining mid-adventure: a late player joins and builds a character, is kicked as an NPC, the first player leaves, and the next DM turn is told (#14, new JSON paths under AOT)"
LATE_JAR="$WORK/late-cookies.txt"
curl -fsS -c "$LATE_JAR" "${JSON[@]}" -d '{"username":"late","password":"smoke-test-password","uiLanguage":"en"}' \
  "$URL/api/auth/register" >"$WORK/late.json"
LATE_ID="$(sed -E 's/^\{"id":([0-9]+).*/\1/' "$WORK/late.json")"
curl -fsS -b "$JAR" -X POST "$URL/api/admin/users/${LATE_ID}/unlock" >/dev/null
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/invite-code" >"$WORK/invite2.json"
CODE="$(sed -E 's/.*"inviteCode":"([^"]+)".*/\1/' "$WORK/invite2.json")"
curl -fsS -b "$LATE_JAR" "${JSON[@]}" -d "{\"code\":\"${CODE}\"}" "$URL/api/adventures/join" | grep_q '"status":"requested"' || fail "the late join request was refused"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/join-requests/${LATE_ID}/approve" >/dev/null || fail "the late join request was not approved"
curl -fsS -b "$LATE_JAR" "${JSON[@]}" -d '{"name":"Nachzuegler","attributes":[{"name":"Kraft","value":0},{"name":"Witz","value":1}]}' \
  "$URL/api/adventures/${ADVENTURE_ID}/characters" | grep_q '"status":"playing"' || fail "the late player could not build a character mid-adventure"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/leave")"
[[ "$STATUS" == "409" ]] || fail "the host could leave (status $STATUS instead of 409)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X POST "${JSON[@]}" -d '{"npc":true}' "$URL/api/adventures/${ADVENTURE_ID}/players/${LATE_ID}/kick")"
[[ "$STATUS" == "403" ]] || fail "a player could kick (status $STATUS instead of 403)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X POST "${JSON[@]}" -d '{"npc":true,"block":false}' "$URL/api/adventures/${ADVENTURE_ID}/players/${LATE_ID}/kick")"
[[ "$STATUS" == "204" ]] || fail "the host could not kick the late player (status $STATUS)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$LATE_JAR" "$URL/api/adventures/${ADVENTURE_ID}")"
[[ "$STATUS" == "404" ]] || fail "a kicked player still sees the adventure (status $STATUS instead of 404)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/leave")"
[[ "$STATUS" == "204" ]] || fail "the player could not leave (status $STATUS)"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/adventures/${ADVENTURE_ID}/round")"
[[ "$STATUS" == "404" ]] || fail "a player who left still sees the round (status $STATUS instead of 404)"
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters" | tee "$WORK/cast.json"
echo
grep -q '"status":"npc","formerPlayer":{"id":[0-9]*,"username":"late"},"departure":"kicked","departureOpen":true' "$WORK/cast.json" \
  || fail "the kicked player's character is not an NPC"
grep -q '"status":"written_out","formerPlayer":{"id":[0-9]*,"username":"player"},"departure":"left"' "$WORK/cast.json" || fail "the leaver's character is not written out"
# Round 10's DM turn runs on a smaller narration context, so its older rounds no longer fit verbatim and are compacted into their round
# summaries and chapter 1's (#19, #21, checked below); the utility model keeps 8,192 tokens for the Archivist.
# 5,600 tokens leave the retrieved facts their whole cap (#108): 8% of (5,600 - 1,400 for the reply) x 2.75 characters per token = 924
# characters. The ten "bemerkt" facts of rounds 0 to 9 rank before the first "betreten" one, and they take 718 with it. (On 4,600 tokens the
# section had what the other sections left, 200 characters, for the 198 of two "bemerkt" facts and the shorter "betreten" one after them; since
# #110 round 9's action, shown empty there before, takes the room of the last.)
# The rounds are compacted up to about 7,000 tokens.
SMALL_CONTEXT="${SMOKE_SMALL_CONTEXT:-5600}"
PROVIDER_BODY="\"name\":\"fake\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"narrationModel\":\"fake-7b\""
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d "{${PROVIDER_BODY},\"contextSize\":${SMALL_CONTEXT},\"utilityContextSize\":8192}" \
  "$URL/api/admin/providers/${PROVIDER_ID}" >/dev/null || fail "the provider's context could not be made smaller"
# Round 10's DM turn reads the memory checked below. It waits for a memory pass under way (round 9's Archivist, which round 10's action starts),
# but not for a job that failed and waits for its retry: play never waits for one (spec §5, ADR-0027). So before the action, the memory of
# rounds 0 to 8 is written: their Archivist's and chapters jobs done, chapter 1's close with its synopsis among them (#63).
memory_settled() { memory --max-time "$PROBE_TIME" | "$PYTHON" -c '
import json, sys
memory = json.load(sys.stdin)
jobs, chapter_jobs = memory["jobs"], memory["chapterJobs"]
done = all(j["state"] == "done" for j in jobs + chapter_jobs)
final = {j["round"] for j in jobs} == {j["round"] for j in chapter_jobs} >= set(range(9))
sys.exit(0 if done and final and any(s["throughRound"] == 1 for s in memory["synopses"]) else 1)'; }
wait_for memory_settled || { memory >&2; echo >&2; fail "the memory of rounds 0 to 8 (chapter 1's synopsis among it) was not written before round 10"; }
# The host is the only player left: their action starts round 10's DM turn, which is told about the changes and lists the NPC.
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"round":10,"text":"Die Wache bleibt allein."}' "$URL/api/adventures/${ADVENTURE_ID}/action" >/dev/null \
  || fail "round 10's action was refused"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":11,"phase":"players"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":11,"phase":"players"' || fail "round 10's DM turn did not come on the smaller context"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d "{${PROVIDER_BODY},\"contextSize\":8192}" "$URL/api/admin/providers/${PROVIDER_ID}" >/dev/null \
  || fail "the provider's context could not be restored"
curl -sS -N --max-time 3 -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/events" >"$WORK/cast-feed.txt" || true
grep -q 'event: player_joined' "$WORK/cast-feed.txt" || fail "no player_joined event in the feed"
grep -q 'event: character_joined' "$WORK/cast-feed.txt" || fail "no character_joined event in the feed"
grep -q '"username":"late","kicked":true,"characterId":[0-9]*,"characterName":"Nachzuegler","status":"npc"' "$WORK/cast-feed.txt" || fail "no player_left event for the kick"
grep -q '"username":"player","kicked":false' "$WORK/cast-feed.txt" || fail "no player_left event for the leaver"
grep -q '"round":10,"attempt":1,"text":"[^"]*read-cast-changes read-npcs' "$WORK/cast-feed.txt" || fail "round 10's DM turn was not told about the cast changes and the NPC"

echo "== embeddings: the provider's embeddings endpoint is tested, the adventure's memories are embedded in the background, and round 10's regenerated turn's retrieval adds the cosine (#24, new JSON types and float parsing under AOT)"
# Two facts of round 8 alike in all the full-text search and the score see (importance, round, the cave as their entity, as many words and
# letters) but for one word: the cosine alone can tell them apart. Round 10's action is the guard staying "allein"; the fake LLM's vectors read
# "einsam" as "allein". Without the cosine the twins tie, and the tie goes to the older: the golden one.
"$PYTHON" - "$GhostQuill__DataDirectory/ghostquill.db" "$ADVENTURE_ID" <<'PY' || fail "could not add round 8's facts"
import sqlite3, sys
with sqlite3.connect(sys.argv[1], timeout=30) as db:
    db.execute("PRAGMA foreign_keys = ON")
    for how in ("golden", "einsam"):
        (memory,) = db.execute("INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at) "
                               "SELECT adventure_id, round_id, round, 'fact', ?, 10, 'public', 'x' FROM round_archives WHERE adventure_id = ? AND round = 8 "
                               "RETURNING id", (f"Die Tasche liegt {how} in der Drachenhöhle.", int(sys.argv[2]))).fetchone()
        db.execute("INSERT INTO memory_entities (memory_id, position, name) VALUES (?, 0, 'Drachenhöhle')", (memory,))
PY
# From here on the provider has the fake LLM's embeddings endpoint, with nomic's prefixes. Round 10's turn is regenerated on the smaller context
# it was written on, so its verbatim window (checked below) stays where it was.
EMBEDDINGS_BODY="${PROVIDER_BODY},\"embeddingModel\":\"text-embedding-nomic-embed-text-v1.5\",\"embeddingDimension\":768,\"embeddingPrefix\":\"nomic\""
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d "{${EMBEDDINGS_BODY},\"contextSize\":${SMALL_CONTEXT},\"utilityContextSize\":8192}" \
  "$URL/api/admin/providers/${PROVIDER_ID}" >"$WORK/provider-embeddings.json" \
  || fail "the provider's embeddings endpoint could not be saved"
grep -q '"embeddingModel":"text-embedding-nomic-embed-text-v1.5","embeddingDimension":768,"embeddingPrefix":"nomic"' "$WORK/provider-embeddings.json" \
  || fail "the provider's embeddings endpoint was not saved"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/providers/${PROVIDER_ID}/test-embeddings" | tee "$WORK/embedding-test.json"
echo
grep -q '"requestedModel":"text-embedding-nomic-embed-text-v1.5","configuredDimension":768,"dimension":768,"answeringModel":"text-embedding-nomic-embed-text-v1.5","modelSubstituted":false,"latencyMs":[0-9]' \
  "$WORK/embedding-test.json" || fail "the embeddings test did not report the dimension, model and latency"
# The memories archived before the endpoint are backfilled in the background, 16 to a call.
timeout "$SLOW_TIME" "$PYTHON" - "$GhostQuill__DataDirectory/ghostquill.db" "$ADVENTURE_ID" <<'PY' || fail_bounded $? "the wait for the memories' vectors" "the adventure's memories were not embedded"
import sqlite3, sys, time
for _ in range(150):
    with sqlite3.connect(sys.argv[1], timeout=30) as db:
        (missing,) = db.execute("SELECT COUNT(*) FROM memories m WHERE m.adventure_id = ? AND NOT EXISTS (SELECT 1 FROM memory_vectors v "
                                "WHERE v.memory_id = m.id AND v.model = 'text-embedding-nomic-embed-text-v1.5' AND v.dimension = 768 AND v.prefix = 'nomic' "
                                "AND length(v.vector) = 3072)", (int(sys.argv[2]),)).fetchone()
    if missing == 0:
        break
    time.sleep(0.2)
assert missing == 0, missing
print("vectors ok")
PY
# The host regenerates round 10's turn (still in its edit window): its retrieval embeds the query with nomic's query prefix.
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"round":10}' "$URL/api/adventures/${ADVENTURE_ID}/turn/regenerate" | grep_q '"phase":"regenerating"' \
  || fail "the host could not regenerate round 10's DM turn"
for _ in $(seq 1 100); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/round" | grep_q '"round":11,"phase":"players"' && break; sleep 0.2; done
calls_regenerated() { curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" >"$WORK/calls-embedding.json" \
  && "$PYTHON" -c 'import json, sys; calls = json.load(open(sys.argv[1], encoding="utf-8"))["calls"]; sys.exit(0 if any(c["purpose"] == "regeneration" and c["round"] == 10 for c in calls) else 1)' "$WORK/calls-embedding.json"; }
for _ in $(seq 1 50); do calls_regenerated && break; sleep 0.2; done
calls_regenerated || fail "round 10's regeneration is not in the call log"
QUERY_CALL_ID="$("$PYTHON" -c 'import json, sys; print(next(c["id"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["calls"] if c["purpose"] == "embedding" and c["round"] == 10 and c["outcome"] == "ok"))' "$WORK/calls-embedding.json")" \
  || fail "round 10's query embedding is not in the call log"
curl -fsS -b "$JAR" "$URL/api/admin/calls/${QUERY_CALL_ID}" >"$WORK/query-call.json"
grep -q '"messages":\[{"role":"input","content":"search_query: Die Wache bleibt allein.' "$WORK/query-call.json" \
  || fail "round 10's query embedding did not embed the round with the query prefix"
REGENERATION_CALL_ID="$("$PYTHON" -c 'import json, sys; print(next(c["id"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["calls"] if c["purpose"] == "regeneration" and c["round"] == 10))' "$WORK/calls-embedding.json")"
curl -fsS -b "$JAR" "$URL/api/admin/calls/${REGENERATION_CALL_ID}" >"$WORK/regeneration-call.json"
"$PYTHON" - "$WORK/regeneration-call.json" <<'PY' || fail "round 10's regenerated retrieval does not reflect the cosine"
import json, sys
call = json.load(open(sys.argv[1], encoding="utf-8"))
last = call["messages"][-1]["content"]
notes = last[:last.rindex("</dm-notes>")]
remembered = notes[notes.index("Erinnert:"):].splitlines()[1:]
# Of round 8's twin facts, which tie without the cosine (and then the older, the golden one, goes first), the one the round means to the vectors
# comes first.
lonely = "- Runde 8: Die Tasche liegt einsam in der Drachenhöhle."
golden = "- Runde 8: Die Tasche liegt golden in der Drachenhöhle."
assert lonely in remembered and (golden not in remembered or remembered.index(lonely) < remembered.index(golden)), remembered
print(f"cosine: the lonely bag is line {remembered.index(lonely) + 1} of {len(remembered)}, the golden one "
      + (f"line {remembered.index(golden) + 1}" if golden in remembered else "not retrieved"))
PY
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d "{${EMBEDDINGS_BODY},\"contextSize\":8192}" "$URL/api/admin/providers/${PROVIDER_ID}" >/dev/null \
  || fail "the provider's context could not be restored"

curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/pause" | grep_q '"state":"paused"' || fail "pause failed"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/resume" | grep_q '"state":"active"' || fail "resume failed"
curl -fsS -b "$JAR" -X POST "$URL/api/adventures/${ADVENTURE_ID}/finish" | grep_q '"state":"finished"' || fail "finish failed"
# Round 8's extracted tag applied when its turn became final (round 9's first action).
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}" | grep_q '"hp":6,' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/adventures/${ADVENTURE_ID}/characters/${CHARACTER_ID}" | grep_q '"hp":6,' \
  || fail "the last turn's mechanics did not apply when the adventure finished"

echo "== Archivist: every final turn is archived as memories, threads and entity cards with their history, read back by the admin and rebuilt (#17, #18, JSON chat and new JSON types under AOT)"
# Rounds 0 to 10 have DM turns (round 10's came with #14's section); finishing made round 10's final (round 11 never got one): eleven final rounds.
# Each final round's chapters job runs after its Archivist job (#21), so once all eleven are done, so is the Archivist (and the last close).
chapters_done() { memory --max-time "$PROBE_TIME" | "$PYTHON" -c 'import json, sys; jobs = json.load(sys.stdin)["chapterJobs"]; sys.exit(0 if len(jobs) == 11 and all(j["state"] == "done" for j in jobs) else 1)'; }
wait_for chapters_done || { memory >&2; echo >&2; fail "the memory of the eleven final rounds was not written in time"; }
memory | tee "$WORK/memory.json"
echo
"$PYTHON" - "$WORK/memory.json" <<'PY' || fail "the Archivist's memory is wrong"
import json, sys
memory = json.load(open(sys.argv[1], encoding="utf-8"))
assert [r["round"] for r in memory["rounds"]] == list(range(11)), memory["rounds"]
summaries = [m for m in memory["memories"] if m["kind"] == "round_summary"]
assert len(summaries) == 11 and summaries[0]["text"].startswith("In Runde 0 handelten J"), summaries[0]
facts = [m for m in memory["memories"] if m["kind"] == "fact"]
assert any(f["visibility"] == "dm_only" for f in facts) and any(f["visibility"] == "public" for f in facts), facts
assert all(1 <= m["importance"] <= 10 for m in memory["memories"])
assert any("Drachenhöhle" in f["entities"] for f in facts), facts
[thread] = memory["threads"]
assert thread["title"] == "Die Drachenhöhle" and thread["status"] == "open", thread
assert [e["change"] for e in thread["entries"]] == ["open"] + ["update"] * 10, thread["entries"]
assert all(j["state"] == "done" for j in memory["jobs"]) and len(memory["jobs"]) == 11, memory["jobs"]
# Entity cards (#18): created in round 0, a note per later round, the description superseded in round 2 and kept in the history.
cards = {c["name"]: c for c in memory["cards"]}
assert set(cards) == {"Drache", "Drachenhöhle", "Nachzuegler", "Zirrax"}, cards
# The late player kicked as an NPC (#14) got a card linked to the character once round 10, which told the DM, was archived.
npc = cards["Nachzuegler"]
assert npc["kind"] == "npc" and npc["origin"] == "character" and npc["characterId"] and npc["round"] == 10, npc
dragon = cards["Drache"]
assert dragon["kind"] == "npc" and dragon["status"] == "active" and dragon["aliases"] == ["der Drache", "Drachen"], dragon
# The host pinned the card (#22) before round 2, whose Archivist wanted a new description: refused, its notes still added.
assert dragon["description"] == "Ein alter Drache, vom Host festgelegt." and len(dragon["pinned"]) == 6, dragon
assert [(h["round"], h["value"], h["source"], h["pinned"]) for h in dragon["history"] if h["field"] == "description"] == [
    (0, "Ein alter Drache, der in der Höhle schläft.", "archivist", False), (1, "Ein alter Drache, vom Host festgelegt.", "host", True)], dragon["history"]
assert [n["round"] for n in dragon["notes"]] == list(range(1, 11)) and all(n["visibility"] == "dm_only" for n in dragon["notes"]), dragon["notes"]
# Facts link to the cards they name.
cave = [f for f in facts if "Drachenhöhle" in f["entities"]][0]
assert cave["entityCards"][cave["entities"].index("Drachenhöhle")] == cards["Drachenhöhle"]["id"], cave
# Round 3's Archivist told its own secret in the summary and on a public card (#68): both withheld, and kept as DM-only memory.
assert [r["dropped"] for r in memory["rounds"]] == [0, 0, 1, 2] + [0] * 7, memory["rounds"]
assert not any("Rubin" in m["text"] for m in memory["memories"]), memory["memories"]
kobold = cards["Zirrax"]
assert kobold["description"] == "Ein Kobold." and kobold["visibility"] == "public", kobold
assert [(n["round"], n["text"], n["visibility"]) for n in kobold["notes"]] == [(3, "Zirrax hütet Rubine.", "dm_only")], kobold["notes"]
# Chapters (#21): the host ended chapter 1 with round 1; chapter 2 (from round 2) closed when the adventure finished (#22). Closing chapter 1
# wrote its summary from its rounds' summaries and the synopsis from it; closing chapter 2 refreshed the synopsis from both.
[chapter, last] = memory["chapters"]
assert (chapter["number"], chapter["firstRound"], chapter["lastRound"], chapter["closedBy"], chapter["roundsSummarized"]) == (1, 0, 1, "host", 2), chapter
assert chapter["summary"].startswith("fake-chapter-summary: In Kapitel 1 (Runden 0 bis 1)"), chapter
assert (last["number"], last["firstRound"], last["lastRound"], last["closedBy"], last["roundsSummarized"]) == (2, 2, 10, "host", 9), last
[synopsis, first] = memory["synopses"]
assert synopsis["text"].startswith("fake-synopsis: Die Geschichte bisher, aus 2 Kapiteln") and synopsis["throughRound"] == 10, synopsis
assert first["text"].startswith("fake-synopsis: Die Geschichte bisher, aus 1 Kapiteln") and first["throughRound"] == 1, first
assert all(j["state"] == "done" for j in memory["chapterJobs"]) and len(memory["chapterJobs"]) == 11, memory["chapterJobs"]
print("memory ok")
PY
for _ in $(seq 1 50); do curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" | grep_q '"purpose":"archivist"' && break; sleep 0.2; done
curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" | grep_q '"purpose":"archivist".*"jsonMode":"json_schema"' \
  || fail "the Archivist's JSON chat is not in the call log"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/memory")"
[[ "$STATUS" == "403" ]] || fail "a player's memory request returned $STATUS instead of 403"
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"fromRound":0}' "$URL/api/admin/adventures/${ADVENTURE_ID}/memory/rebuild" | grep_q '"rounds":11' \
  || fail "the rebuild did not queue the adventure's eleven final rounds"
wait_for chapters_done || { memory >&2; echo >&2; fail "the rebuilt memory was not written in time"; }
memory >"$WORK/rebuilt.json"
"$PYTHON" - "$WORK/rebuilt.json" <<'PY' || fail "the rebuilt memory is wrong"
import json, sys
memory = json.load(open(sys.argv[1], encoding="utf-8"))
assert [r["round"] for r in memory["rounds"]] == list(range(11)), memory["rounds"]
assert len(memory["threads"]) == 1 and len(memory["threads"][0]["entries"]) == 11, memory["threads"]
assert sum(m["kind"] == "round_summary" for m in memory["memories"]) == 11
cards = {c["name"]: c for c in memory["cards"]}
assert set(cards) == {"Drache", "Drachenhöhle", "Nachzuegler", "Zirrax"} and len(cards["Drache"]["notes"]) == 10, memory["cards"]
# The host's pinned values stay through the rebuild, and round 2's Archivist is refused again (#22).
assert [(h["round"], h["source"]) for h in cards["Drache"]["history"] if h["field"] == "description"] == [(0, "archivist"), (1, "host")], cards["Drache"]["history"]
assert cards["Drache"]["description"] == "Ein alter Drache, vom Host festgelegt.", cards["Drache"]
assert [r["dropped"] for r in memory["rounds"]] == [0, 0, 1, 2] + [0] * 7, memory["rounds"]
# The secret of round 3 stays DM-only after the rebuild (#68).
assert cards["Zirrax"]["description"] == "Ein Kobold." and len(cards["Zirrax"]["notes"]) == 1, cards["Zirrax"]
assert not any("Rubin" in m["text"] for m in memory["memories"]), memory["memories"]
# The chapters closed again where the host ended them (chapter 2 at the finish), and the synopses were written again from them (#21, #22).
assert [(c["firstRound"], c["lastRound"], c["closedBy"]) for c in memory["chapters"]] == [(0, 1, "host"), (2, 10, "host")], memory["chapters"]
assert [s["throughRound"] for s in memory["synopses"]] == [10, 1], memory["synopses"]
print("rebuild ok")
PY

echo "== DM prompt with memory: a later DM turn reads the synopsis, its compacted older rounds' chapter and round summaries, a triggered entity card and retrieved facts, and the model's calibration is stored (#19, #20, #21)"
curl -fsS -b "$JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/calls" >"$WORK/calls-memory.json"
MEMORY_CALL_ID="$("$PYTHON" -c 'import json, sys; print(next(c["id"] for c in json.load(open(sys.argv[1], encoding="utf-8"))["calls"] if c["purpose"] == "dm_turn" and c["round"] == 10))' "$WORK/calls-memory.json")"
curl -fsS -b "$JAR" "$URL/api/admin/calls/${MEMORY_CALL_ID}" >"$WORK/memory-call.json"
"$PYTHON" - "$WORK/memory-call.json" "$GhostQuill__DataDirectory/ghostquill.db" <<'PY' || fail "round 10's DM prompt does not read the memory"
import json, re, sqlite3, sys
call = json.load(open(sys.argv[1], encoding="utf-8"))
# Where round 10's verbatim window started, as the server recorded it (whatever the calibration made of the smaller context).
with sqlite3.connect(sys.argv[2], timeout=30) as db:
    (start,) = db.execute("SELECT d.verbatim_from FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 10 AND d.status = 'done' "
                          "ORDER BY d.attempt DESC LIMIT 1").fetchone()
    # The adventure's own memory index (#20, ADR-0028): its DM turns' retrievals made its two FTS5 tables and recorded how far they indexed;
    # finishing the adventure dropped them again (no DM turn reads them any more).
    (tables,) = db.execute("SELECT COUNT(*) FROM sqlite_master WHERE name IN (?, ?)",
                           (f"memory_words_{call['adventureId']}", f"memory_trigrams_{call['adventureId']}")).fetchone()
    (versions,) = db.execute("SELECT COUNT(*) FROM memory_versions WHERE adventure_id = ? AND version > 0", (call['adventureId'],)).fetchone()
assert tables == 0 and versions == 1, (tables, versions)
prompt = "\n".join(m["content"] for m in call["messages"])
last = call["messages"][-1]["content"]
system = call["messages"][0]["content"]
# On the smaller context the older rounds are compacted: the window starts later, the round before it is there as its summary, and the opening
# is no longer verbatim.
assert start and start > 0, start
assert "<earlier-rounds>" in system and f"Runde {start - 1}: In Runde {start - 1} handelten" in system, (start, system[-3000:])
assert all(int(n) < start for n in re.findall(r"^Runde (\d+): ", system[system.index("<earlier-rounds>\n"):], re.M)), (start, system[-3000:])
assert not any(m["role"] == "assistant" and "Willkommen, Reisende" in m["content"] for m in call["messages"]), [m["content"][:60] for m in call["messages"]]
# The cave, which the newest DM turn names, is a card in the round's notes, before the actions.
assert "<dm-notes>" in last and "### Drachenhöhle (Ort)" in last, last[:2000]
assert last.index("<dm-notes>") < last.index("Runde 10: was die Spielerfiguren jetzt tun"), last[:2000]
# The open thread is in the system message.
assert "<open-threads>" in system and "Die Drachenhöhle:" in system, system[-2000:]
# The synopsis comes third, after the bible and before the sheets (#21).
assert "## Die Geschichte bisher\n<synopsis>\nfake-synopsis: Die Geschichte bisher, aus 1 Kapiteln" in system, system[:4000]
assert system.index("<synopsis>") < system.index("<character-sheets>"), system[:4000]
# Retrieved memories (#20): facts of earlier rounds about the cave and the character the round is about, the DM-only ones marked secret, in the
# round's notes after the cards; no round summary the prompt already shows.
notes = last[:last.rindex("</dm-notes>")]
assert "Erinnert:" in notes and notes.index("### Drachenhöhle (Ort)") < notes.index("Erinnert:"), notes[-2000:]
remembered = notes[notes.index("Erinnert:"):].splitlines()[1:]
assert remembered and all(re.match(r"^- Runde \d+: ", line) for line in remembered), remembered
assert all(int(re.match(r"^- Runde (\d+): ", line).group(1)) < 10 for line in remembered), remembered
assert any(re.match(r"^- Runde \d+: .* hat die Drachenhöhle betreten\.$", line) for line in remembered), remembered
assert any(re.match(r"^- Runde \d+: Der Drache hat .* schon bemerkt\. \(geheim\)$", line) for line in remembered), remembered
# Best first: of facts alike but for their round, the newer comes first.
noticed = [int(re.match(r"^- Runde (\d+): ", line).group(1)) for line in remembered if "schon bemerkt" in line]
assert noticed[0] == 9 and noticed == sorted(noticed, reverse=True), remembered
assert not any("handelten" in line and f"Runde {n}:" in line for line in remembered for n in range(start - 1, 10)), remembered
# A chapter summary or the synopsis is never retrieved as a memory too (#20 indexes the memories only).
assert not any("fake-chapter-summary" in line or "fake-synopsis" in line for line in remembered), remembered
print(f"memory prompt ok: rounds verbatim from {start}, {len(remembered)} memories retrieved")
PY
# Chapter 1 (rounds 0 and 1) stands for its rounds by its summary in the compacted rounds of a later DM turn (#21): in those whose section reaches
# back to it.
for CHAPTER_CALL_ID in $("$PYTHON" -c 'import json, sys; print(" ".join(str(c["id"]) for c in json.load(open(sys.argv[1], encoding="utf-8"))["calls"] if c["purpose"] == "dm_turn" and (c["round"] or 0) >= 3))' "$WORK/calls-memory.json"); do
  curl -fsS -b "$JAR" "$URL/api/admin/calls/${CHAPTER_CALL_ID}" >"$WORK/chapter-call-${CHAPTER_CALL_ID}.json"
done
"$PYTHON" - "$WORK" <<'PY' || fail "no later DM prompt shows chapter 1 by its summary"
import glob, json, sys
shown = 0
for path in glob.glob(f"{sys.argv[1]}/chapter-call-*.json"):
    system = json.load(open(path, encoding="utf-8"))["messages"][0]["content"]
    if "<earlier-rounds>\nKapitel 1 (Runden 0 bis 1): fake-chapter-summary: In Kapitel 1" in system:
        assert "Runde 0: In Runde 0" not in system and "Runde 1: In Runde 1" not in system, system[-3000:]
        assert "fake-synopsis: Die Geschichte bisher" in system, system[:4000]
        shown += 1
assert shown > 0, shown
print("chapter prompt ok", shown)
PY
curl -fsS -b "$JAR" "$URL/api/admin/providers" >"$WORK/providers-calibrated.json"
"$PYTHON" - "$WORK/providers-calibrated.json" <<'PY' || fail "the provider's calibration is not stored"
import json, sys
providers = json.load(open(sys.argv[1], encoding="utf-8"))
fake = next(p for p in providers if p["name"] == "fake")
german = [c for c in fake["calibrations"] if c["model"] == "fake-7b" and c["language"] == "de"]
assert german and german[0]["promptSamples"] >= 5 and 2.5 < german[0]["promptCharsPerToken"] < 3.7, fake["calibrations"]
assert 1024 <= fake["dmContextMinimum"] <= fake["contextSize"], fake
print("calibration ok")
PY

echo "== admin tooling: server settings, the adventure list's last activity, a given-up turn final job listed and skipped (#30, new JSON types under AOT)"
curl -fsS -b "$JAR" "$URL/api/admin/settings" | grep_q '"chapterFallbackRounds":10' || fail "the chapter fallback setting is missing"
curl -fsS -b "$JAR" -X PUT "${JSON[@]}" -d '{"chapterFallbackRounds":12,"maxPlayersCeiling":7}' "$URL/api/admin/settings" \
  | grep_q '"maxPlayersCeiling":7,"actionMaxLength":20000,"callLogRetentionDays":14,"chapterFallbackRounds":12' || fail "the settings were not saved"
STATUS="$(curl -s -o "$WORK/bad-setting.json" -w '%{http_code}' -b "$JAR" -X PUT "${JSON[@]}" -d '{"chapterFallbackRounds":1}' "$URL/api/admin/settings")"
[[ "$STATUS" == "400" ]] && grep -q '"error":"invalid_chapter_fallback_rounds"' "$WORK/bad-setting.json" || fail "an out-of-range setting returned $STATUS"
curl -fsS -b "$JAR" "$URL/api/admin/adventures" | grep_q '"lastActivityAt":"[^"]*","failedJobs":0' || fail "the adventure list has no last activity"
# Give up the Archivist's job of round 9 by hand (a provider failing on every try would), then list and skip it.
"$PYTHON" - "$GhostQuill__DataDirectory/ghostquill.db" <<'PY' || fail "could not give up a job"
import sqlite3, sys
with sqlite3.connect(sys.argv[1], timeout=30) as db:
    changed = db.execute("UPDATE turn_final_jobs SET state = 'failed', attempts = 8, last_error = 'hook_failed', finished_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') "
                         "WHERE hook = 'archivist' AND round = 9 AND state = 'done'").rowcount
    assert changed == 1, changed
PY
curl -fsS -b "$JAR" "$URL/api/admin/turn-final-jobs" | tee "$WORK/failed-jobs.json"
echo
"$PYTHON" - "$WORK/failed-jobs.json" <<'PY' || fail "the given-up job is not listed"
import json, sys
[job] = json.load(open(sys.argv[1], encoding="utf-8"))
assert (job["round"], job["hook"], job["error"], job["attempts"]) == (9, "archivist", "hook_failed", 8), job
assert job["adventureTitle"] and job["failedAt"], job
print("given-up job ok")
PY
JOB_ID="$("$PYTHON" -c 'import json,sys; print(json.load(open(sys.argv[1], encoding="utf-8"))[0]["id"])' "$WORK/failed-jobs.json")"
curl -fsS -b "$JAR" "$URL/api/admin/adventures" | grep_q '"failedJobs":1' || fail "the adventure's row does not count its given-up job"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X POST "$URL/api/admin/turn-final-jobs/${JOB_ID}/skip")"
[[ "$STATUS" == "403" ]] || fail "a player's skip returned $STATUS instead of 403"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$JAR" -X POST "$URL/api/admin/turn-final-jobs/${JOB_ID}/skip")"
[[ "$STATUS" == "204" ]] || fail "the admin's skip returned $STATUS"
[[ "$(curl -fsS -b "$JAR" "$URL/api/admin/turn-final-jobs")" == "[]" ]] || fail "the skipped job is still listed"
memory | grep_q '"round":9,"state":"skipped"' || fail "the skipped job is not marked skipped"

echo "== export: the host downloads the finished adventure's Markdown story and its JSON data, admins too, the player who left cannot (#26, the export's JSON contract under AOT)"
EXPORT_URL="$URL/api/adventures/${ADVENTURE_ID}/export"
# An export reads the whole adventure, feed included: as long as the server's slower work may take.
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -D "$WORK/export-md.headers" -o "$WORK/export.md" "$EXPORT_URL/markdown" || fail "the Markdown export failed"
grep -qi '^content-disposition: attachment; filename=die-versunkene-krone\.md' "$WORK/export-md.headers" || fail "the Markdown export is not a download"
grep -qi '^cache-control: no-store' "$WORK/export-md.headers" || fail "the Markdown export may be cached"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -o "$WORK/export.json" "$EXPORT_URL/json" || fail "the JSON export failed"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -o "$WORK/export-admin.json" "$URL/api/admin/adventures/${ADVENTURE_ID}/export/json" || fail "the admins' JSON export failed"
for FORMAT in markdown json; do
  # The player left in #14's section: an outsider now, who learns nothing of the adventure.
  STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$EXPORT_URL/$FORMAT")"
  [[ "$STATUS" == "404" ]] || fail "a former player's $FORMAT export returned $STATUS instead of 404"
  STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" "$URL/api/admin/adventures/${ADVENTURE_ID}/export/$FORMAT")"
  [[ "$STATUS" == "403" ]] || fail "a non-admin's $FORMAT export on the admins' route returned $STATUS instead of 403"
  STATUS="$(curl -s -o /dev/null -w '%{http_code}' "$EXPORT_URL/$FORMAT")"
  [[ "$STATUS" == "401" ]] || fail "an anonymous $FORMAT export returned $STATUS instead of 401"
done
"$PYTHON" - "$WORK/export.md" "$WORK/export.json" "$WORK/export-admin.json" "$LLM_PORT" <<'PY' || fail "the export is wrong"
import json, sys
story = open(sys.argv[1], encoding="utf-8").read()
# The story in the adventure language, under its chapters' headings, without anything DM-only or the OOC chat.
assert story.startswith("# Die versunkene Krone\n"), story[:200]
for heading in ("## Charaktere\n", "## Kapitel 1\n", "### Eröffnung\n", "### Runde 1\n", "## Kapitel 2\n", "### Runde 10\n"):
    assert heading in story, (heading, story[:2000])
assert story.index("## Kapitel 1\n") < story.index("### Eröffnung\n") < story.index("### Runde 1\n") < story.index("## Kapitel 2\n"), story[:2000]
for secret in ("Der König lebt", "Der Drache regt sich", "schon bemerkt", "Rubine", "[[", "first-ooc", "Die Drachenhöhle:"):
    assert secret not in story, secret
data = json.load(open(sys.argv[2], encoding="utf-8"))
assert json.load(open(sys.argv[3], encoding="utf-8"))["adventure"]["id"] == data["adventure"]["id"]
assert (data["format"], data["version"]) == ("ghostquill-adventure", 1), (data["format"], data["version"])
assert list(data) == ["format", "version", "exportedAt", "adventure", "players", "characters", "bible", "rounds", "memory", "feed", "usage"], list(data)
assert list(data["memory"]) == ["archivedRounds", "memories", "threads", "cards", "chapters", "chapterEnds", "synopses"], list(data["memory"])
adventure = data["adventure"]
assert (adventure["title"], adventure["state"], adventure["language"], adventure["host"]) == ("Die versunkene Krone", "finished", "de", "smoke"), adventure
assert adventure["premise"] == "Ein Königreich steigt aus dem Meer." and adventure["attributes"] == ["Kraft", "Witz"], adventure
assert data["characters"] and all(c["attributes"] for c in data["characters"]), data["characters"]
assert "Der König lebt" in data["bible"]["text"], data["bible"]
rounds = data["rounds"]
assert [r["number"] for r in rounds][:11] == list(range(11)), [r["number"] for r in rounds]
assert all(any(a["status"] == "done" for a in r["attempts"]) for r in rounds[:11]), rounds[:11]
assert any(a["kind"] == "edited" for r in rounds for a in r["attempts"]), "no edited attempt"
assert any(r["rolls"] for r in rounds) and any(t["kind"] == "check" for r in rounds for a in r["attempts"] for t in a["mechanics"]), "no roll or tag"
memory = data["memory"]
assert [r["round"] for r in memory["archivedRounds"]] == list(range(11)), memory["archivedRounds"]
assert any(m["visibility"] == "dm_only" for m in memory["memories"]), "no DM-only memory"
assert memory["threads"] and memory["threads"][0]["history"], memory["threads"]
dragon = next(c for c in memory["cards"] if c["name"] == "Drache")
assert any(v["source"] == "host" and v["pinned"] for v in dragon["values"]) and all(n["visibility"] == "dm_only" for n in dragon["notes"]), dragon
assert [(c["firstRound"], c["lastRound"]) for c in memory["chapters"]] == [(0, 1), (2, 10)], memory["chapters"]
assert len(memory["synopses"]) == 2 and memory["synopses"][-1]["throughRound"] == 10, memory["synopses"]
assert any(e["type"] == "ooc" and "first-ooc" in e["data"]["text"] for e in data["feed"]), "no OOC chat in the feed"
assert data["usage"]["calls"] > 0, data["usage"]
text = open(sys.argv[2], encoding="utf-8").read()
# Letters as they are, never a credential, the provider's address, a vector or the memory index.
assert "Königreich" in text and "\\u00F6" not in text
for absent in ("readingPosition", "reading_position", "smoke-key", f"127.0.0.1:{sys.argv[4]}", "passwordHash", "inviteCode", "vector", "memory_words_"):
    assert absent not in text, absent
print("export ok")
PY

echo "== backup now: SQLite online backup into the data directory, listed (native SQLite backup API under AOT)"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -b "$JAR" -X POST "$URL/api/admin/backups" | tee "$WORK/backup.json"
echo
BACKUP_NAME="$(sed -E 's/.*"name":"([^"]+)".*/\1/' "$WORK/backup.json")"
[[ "$BACKUP_NAME" =~ ^ghostquill-[0-9]{8}-[0-9]{6}\.db$ ]] || fail "unexpected backup name '$BACKUP_NAME'"
BACKUP_FILE="$WORK/data/backups/$BACKUP_NAME"
[[ -s "$BACKUP_FILE" ]] || fail "backup file not written"
"$PYTHON" - "$BACKUP_FILE" "$WORK/data/ghostquill.db" <<'PY' || fail "backup is not a consistent copy"
import sqlite3, sys
backup = sqlite3.connect(f"file:{sys.argv[1]}?mode=ro", uri=True)
live = sqlite3.connect(f"file:{sys.argv[2]}?mode=ro", uri=True)
assert backup.execute("PRAGMA integrity_check").fetchone()[0] == "ok"
assert backup.execute("PRAGMA user_version").fetchone()[0] == live.execute("PRAGMA user_version").fetchone()[0] > 0
assert backup.execute("SELECT COUNT(*) FROM adventures").fetchone()[0] == 1
print("backup ok")
PY
curl -fsS -b "$JAR" "$URL/api/admin/backups" | tee "$WORK/backups.json"
echo
grep -q "\"name\":\"${BACKUP_NAME}\"" "$WORK/backups.json" || fail "backup not listed"
STATUS="$(curl -s -o /dev/null -w '%{http_code}' -b "$PLAYER_JAR" -X POST "$URL/api/admin/backups")"
[[ "$STATUS" == "403" ]] || fail "a player's backup request returned $STATUS instead of 403"

echo "== a provider that cannot be reached: the server log and what fail() prints of the call log say why, in enum names (#65, under AOT)"
curl -fsS -b "$JAR" "${JSON[@]}" -d '{"name":"nobody","baseUrl":"http://127.0.0.1:1/v1","narrationModel":"fake-7b"}' "$URL/api/admin/providers" >"$WORK/nobody.json"
NOBODY_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/nobody.json")"
CURL_MAX_TIME=$SLOW_TIME curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${NOBODY_ID}/test-stream?prompt=smoke-prompt" | grep_q '"error":"connection_failed"' \
  || fail "a provider nobody runs did not end as connection_failed"
wait_for grep -q "The LLM call provider_test failed: connection_failed (ConnectionError, ConnectionRefused). Adventure none, round none, provider ${NOBODY_ID}." "$WORK/server.log" \
  || fail "the server log does not say why the connection failed"
# The call log is written in the background.
prints_failed_calls() {
  failed_calls 3>"$WORK/failed-calls.txt"
  grep -q ' provider_test, adventure none, round none: connection_failed (ConnectionError, ConnectionRefused)' "$WORK/failed-calls.txt"
}
wait_for prints_failed_calls || { cat "$WORK/failed-calls.txt" >&2; fail "the failed calls do not say why the connection failed"; }
cat "$WORK/failed-calls.txt"
grep -q ' dm_turn, adventure 1, round 6: provider_error' "$WORK/failed-calls.txt" || fail "round 6's failed DM turn is not among the failed calls"
if grep -q 'smoke-\|127\.0\.0\.1' "$WORK/failed-calls.txt"; then fail "the failed calls show a prompt, a key or an address"; fi
# The fake LLM's side of a failed call, which fail() prints too (#78): the refused json_object of the JSON chat's fallback chain, step by step.
"$PYTHON" - "$LLM_LOG" <<'PY' || fail "the fake LLM's connection log is wrong"
import re, sys
text = open(sys.argv[1], encoding="utf-8").read()
number = re.search(r"connection (\d+): read /v1/chat/completions, response_format json_object\n", text)[1]
steps = re.findall(rf"^\d\d:\d\d:\d\d\.\d{{6}} connection {number}: (.*)$", text, re.M)
assert steps == ["accepted", "headers /v1/chat/completions", "read /v1/chat/completions, response_format json_object", "answered 400", "closed"], steps
assert "smoke-" not in text and "Drache" not in text, "the connection log shows a prompt or a key"
PY

echo "== Kestrel HTTPS from configuration"
stop
HTTPS_PORT="${SMOKE_HTTPS_PORT:-5182}"
MSYS2_ARG_CONV_EXCL="/CN" openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=localhost" \
  -keyout "$WORK/key.pem" -out "$WORK/cert.pem" >/dev/null 2>&1 || fail "openssl could not create a test certificate"
(
  unset Urls
  export Kestrel__Endpoints__Https__Url="https://127.0.0.1:${HTTPS_PORT}"
  export Kestrel__Endpoints__Https__Certificate__Path="$WORK/cert.pem"
  export Kestrel__Endpoints__Https__Certificate__KeyPath="$WORK/key.pem"
  exec "$BIN"
) >"$WORK/https.log" 2>&1 &
PID=$!
wait_for curl -fsSk --max-time "$PROBE_TIME" "https://127.0.0.1:${HTTPS_PORT}/health" || { cat "$WORK/https.log" >&2; fail "HTTPS endpoint did not answer"; }

echo "SMOKE OK"
