#!/usr/bin/env bash
# Smoke-tests a published (Native AOT) GhostQuillDM binary: the platform checks, the embedded UI, cookie sign-in,
# Data Protection keys surviving a restart, the cross-origin guard, LLM streaming over SSE, and Kestrel HTTPS
# from configuration. Needs bash, curl, python and openssl. Usage: build/smoke-test.sh <path-to-binary>
set -euo pipefail

BIN="$1"
PORT="${SMOKE_PORT:-5181}"
URL="http://127.0.0.1:${PORT}"
WORK="$(mktemp -d)"
JAR="$WORK/cookies.txt"
export GhostQuill__DataDirectory="$WORK/data"
export Urls="$URL"
PID=""
LLM_PID=""
LLM_PORT="${SMOKE_LLM_PORT:-5199}"
HERE="$(cd "$(dirname "$0")" && pwd)"

cleanup() {
  if [[ -n "$PID" ]]; then kill "$PID" 2>/dev/null || true; wait "$PID" 2>/dev/null || true; fi
  if [[ -n "$LLM_PID" ]]; then kill "$LLM_PID" 2>/dev/null || true; wait "$LLM_PID" 2>/dev/null || true; fi
  rm -rf "$WORK"
}
trap cleanup EXIT

fail() { echo "SMOKE FAIL: $*" >&2; exit 1; }

start() {
  "$BIN" >"$WORK/server.log" 2>&1 &
  PID=$!
  for _ in $(seq 1 50); do
    if curl -fsS "$URL/health" >/dev/null 2>&1; then return 0; fi
    sleep 0.2
  done
  cat "$WORK/server.log" >&2
  fail "server did not become healthy"
}

stop() { kill "$PID"; wait "$PID" 2>/dev/null || true; PID=""; }

# Waits until a command succeeds (up to ~10 s), e.g. a port starting to answer on a slow runner.
wait_for() {
  for _ in $(seq 1 50); do
    if "$@" >/dev/null 2>&1; then return 0; fi
    sleep 0.2
  done
  return 1
}

echo "== self-check"
"$BIN" --self-check | tee "$WORK/self-check.json"
grep -q '"nativeAot":true' "$WORK/self-check.json" || fail "binary is not native AOT"
grep -q '"allPassed":true' "$WORK/self-check.json" || fail "platform checks failed"

echo "== start"
start

echo "== embedded UI"
curl -fsS "$URL/" | grep -q 'js/app.js' || fail "index.html not served"
curl -fsS "$URL/i18n/de.json" | grep -q '"Anmelden"' || fail "German dictionary not served"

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
"$PYTHON" "$HERE/fake-llm.py" "$LLM_PORT" &
LLM_PID=$!
wait_for curl -fsS -X POST -H 'Content-Type: application/json' -d '{}' "http://127.0.0.1:${LLM_PORT}/v1/chat/completions" \
  || fail "fake LLM server did not start"
curl -fsS -b "$JAR" -H 'Content-Type: application/json' \
  -d "{\"name\":\"fake\",\"baseUrl\":\"http://127.0.0.1:${LLM_PORT}/v1\",\"apiKey\":\"smoke-key\",\"narrationModel\":\"fake-7b\"}" \
  "$URL/api/admin/providers" >"$WORK/provider.json"
PROVIDER_ID="$(sed -E 's/.*"id":([0-9]+).*/\1/' "$WORK/provider.json")"
curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER_ID}/test-stream?prompt=hello" | tee "$WORK/stream.txt"
grep -q 'event: delta' "$WORK/stream.txt" || fail "no tokens streamed"
grep -q 'Drachenh' "$WORK/stream.txt" || fail "streamed text missing"
grep -q 'event: usage' "$WORK/stream.txt" || fail "no usage event"
grep -q 'event: done' "$WORK/stream.txt" || fail "stream did not finish"
curl -fsS -N -b "$JAR" "$URL/api/admin/providers/${PROVIDER_ID}/test-stream?prompt=fail" | tee "$WORK/stream-error.txt"
grep -q '"error":"provider_error"' "$WORK/stream-error.txt" || fail "error inside the stream not reported"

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
wait_for curl -fsSk "https://127.0.0.1:${HTTPS_PORT}/health" || { cat "$WORK/https.log" >&2; fail "HTTPS endpoint did not answer"; }

echo "SMOKE OK"
