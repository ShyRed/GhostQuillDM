#!/usr/bin/env bash
# Tests a Linux release archive (#84) as the README's "First start" says: unpacks it into an empty folder and starts the program there without any
# setting, so it must listen on port 5080 and keep its data next to itself; checks its version, waits for its answer and stops it cleanly.
# Usage: build/archive-test.sh <archive.tar.gz> <expected version, e.g. 0.1.0>. Needs bash, curl and GNU coreutils' timeout.
set -euo pipefail

ARCHIVE="$(realpath "$1")"
VERSION="$2"
URL="http://127.0.0.1:5080"
WORK="$(mktemp -d)"
APP="$WORK/app"
LOG="$WORK/server.log"
START_TIME=60
STOP_TIME=30
PID=""

cleanup() {
  local rc=$?
  if (( rc != 0 )) && [[ -f "$LOG" ]]; then echo "-- last lines of the server log:" >&2; tail -n 60 "$LOG" >&2; fi
  if [[ -n "$PID" ]]; then kill -KILL "$PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "ARCHIVE TEST FAIL: $*" >&2; exit 1; }
answers() { curl -fsS --max-time 5 "$URL/health" >/dev/null 2>&1; }

if answers; then fail "something else answers on $URL already"; fi

echo "== unpack ${ARCHIVE##*/}"
mkdir "$APP"
tar -xzf "$ARCHIVE" -C "$APP"
cd "$APP"
ls -l
for file in GhostQuillDM appsettings.json README.md LICENSE licenses; do [[ -e "$file" ]] || fail "$file is missing"; done

echo "== version"
timeout 60 ./GhostQuillDM --self-check >"$WORK/self-check.json" || { cat "$WORK/self-check.json" >&2; fail "the self-check failed or took longer than 60 s"; }
# Up to the commit: "0.1.0+<commit>", whose + is written as \u002B here.
version="$(sed -nE 's/.*"version":"([^"\\+]+).*/\1/p' "$WORK/self-check.json")"
[[ "$version" == "$VERSION" ]] || fail "the program's version is '$version', expected $VERSION"

echo "== start"
./GhostQuillDM >"$LOG" 2>&1 &
PID=$!
deadline=$((SECONDS + START_TIME))
until answers; do
  kill -0 "$PID" 2>/dev/null || fail "the server ended"
  (( SECONDS < deadline )) || fail "the server did not answer within $START_TIME s"
  sleep 0.5
done
curl -fsS --max-time 30 "$URL/" >"$WORK/index.html"
grep -q 'js/app.js' "$WORK/index.html" || fail "the web UI is not served"
[[ -s data/ghostquill.db && -d data/keys ]] || fail "the data folder is not next to the program"

echo "== stop"
kill "$PID"
deadline=$((SECONDS + STOP_TIME))
while kill -0 "$PID" 2>/dev/null; do
  (( SECONDS < deadline )) || fail "the server did not stop within $STOP_TIME s of SIGTERM"
  sleep 0.2
done
rc=0
wait "$PID" || rc=$?
PID=""
(( rc == 0 )) || fail "the server stopped with exit code $rc"
[[ ! -e data/ghostquill.db-wal ]] || fail "the server left its write-ahead log behind"
echo "archive ok"
