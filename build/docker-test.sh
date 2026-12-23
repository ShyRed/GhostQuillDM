#!/usr/bin/env bash
# Tests a Docker image with the README's own Docker commands (#84): the first start, a backup, a restore over changed data after a crash, on a new
# volume without and with the keys, and an update. The commands are read from README.md, so a wrong one fails here, and so does a block with Docker
# commands that this test does not know. Only the image, the names, the port and the backup's file name are replaced. The "docker pull" of the update
# is not run, as the image under test is not published: its image is compared with the one that the update starts.
# Usage: build/docker-test.sh <image> <expected version, e.g. 0.1.0>. Needs Linux with bash, curl, docker and GNU coreutils' timeout.
# Its container, volume and files have names of their own and are removed at the end.
set -euo pipefail

IMAGE="$1"
VERSION="$2"
README="$(cd "$(dirname "$0")/.." && pwd)/README.md"
NAME="ghostquill-docker-test-$$"
VOLUME="$NAME-data"
PORT="${DOCKER_TEST_PORT:-5183}"
URL="http://127.0.0.1:$PORT"
WORK="$(mktemp -d)"
# The README's "current folder", which the helper container writes to as root.
HOST="$WORK/host"
JAR="$WORK/cookies.txt"
# The user of the chiseled .NET images, as the README says.
APP_UID=1654
START_TIME=60
COMMAND_TIME=120
QUERY_TIME=20
# The README's code blocks with Docker commands: each is looked up and run below.
DOCKER_BLOCKS=5
BACKUP=""

# What Docker says about the container: inspect <format>.
inspect() { timeout "$QUERY_TIME" docker inspect -f "$1" "$NAME"; }

cleanup() {
  local rc=$?
  if (( rc != 0 )); then
    echo "-- the container: $(inspect '{{.State.Status}}, exit code {{.State.ExitCode}} {{.State.Error}}' 2>&1)" >&2
    echo "-- its last log lines:" >&2
    timeout "$QUERY_TIME" docker logs --tail 60 "$NAME" >&2 || true
  fi
  # Each step is bounded, and one that fails does not keep the others from running.
  timeout 60 docker rm -f -v "$NAME" >/dev/null 2>&1 || true
  timeout 60 docker volume rm -f "$VOLUME" >/dev/null 2>&1 || true
  timeout 60 docker run --rm -v "$WORK:/work" busybox rm -rf /work/host >/dev/null 2>&1 || true
  rm -rf "$WORK" || true
}
trap cleanup EXIT

fail() { echo "DOCKER TEST FAIL: $*" >&2; exit 1; }

# The code block with <text> under <heading> of the README, for the names of this test. There must be exactly one.
readme() {
  local commands
  commands="$(awk -v heading="$1" -v text="$2" '
    /^```/ { if (inside && active && index(block, text)) { found++; printf "%s", block } inside = !inside; block = ""; next }
    inside { block = block $0 "\n"; next }
    /^#/ { active = ($0 == heading) }
    END { exit (found != 1) }' "$README")" || fail "the README has not exactly one code block with '$2' under '$1'"
  commands="$(sed -E -e "s#ghcr\.io/shyred/ghostquilldm#$IMAGE#g" -e "s#ghostquill-data#$VOLUME#g" -e "s#(^| )ghostquill( |\$)#\1$NAME\2#g" \
    -e "s#-p 8080:8080#-p $PORT:8080#g" -e "s#/host/backup\.db#/host/$BACKUP#g" <<< "$commands")"
  # A command that this test does not know how to redirect must not touch a real server's data.
  if grep -E 'ghcr\.io|ghostquill-data|(^| )ghostquill( |$)|8080:8080|/host/backup\.db' <<< "$commands" | grep -v '^docker pull ' >&2; then
    fail "a README command still has its own names"
  fi
  printf '%s\n' "$commands"
}

# Runs commands of the README in the "current folder", one after the other, as a user would type them.
run() {
  local line
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    echo "\$ $line"
    (cd "$HOST" && timeout "$COMMAND_TIME" bash -c "$line" </dev/null) || fail "exit code $? (124: longer than $COMMAND_TIME s) from: $line"
  done <<< "$1"
}

api() { curl -fsS --connect-timeout 10 --max-time 60 -b "$JAR" -H 'Content-Type: application/json' "$@"; }

# The server answers, with a limit; a container that ended is reported at once.
await_server() {
  local deadline=$((SECONDS + START_TIME))
  until curl -fsS --max-time 5 "$URL/health" >/dev/null 2>&1; do
    [[ "$(inspect '{{.State.Running}}')" == true ]] || fail "the container ended, or docker inspect failed or took longer than $QUERY_TIME s"
    (( SECONDS < deadline )) || fail "the server did not answer within $START_TIME s"
    sleep 0.5
  done
}

create_adventure() { api -d "{\"title\":\"$1\",\"language\":\"en\"}" "$URL/api/adventures" >/dev/null || fail "'$1' was not created"; }

# expect_adventures <title>...: these and no others.
expect_adventures() {
  local got want
  got="$(api "$URL/api/adventures")" || fail "the adventures were not listed"
  got="$(grep -oE '"title":"[^"]*"' <<< "$got" | sort || true)"
  want="$(printf '"title":"%s"\n' "$@" | sort)"
  [[ "$got" == "$want" ]] || fail "the adventures are: ${got//$'\n'/, }; expected: ${want//$'\n'/, }"
}

# The provider test decrypts the API key before it calls the provider. Nothing listens at the provider's address, so connection_failed shows that
# the key could be read, and api_key_unreadable that it could not.
expect_key() {
  local got
  got="$(api "$URL/api/admin/providers/$PROVIDER_ID/test-stream?prompt=hello")" || fail "the provider test did not answer"
  grep -q "\"error\":\"$1\"" <<< "$got" || fail "the provider test said: $got; expected $1"
}

expect_status() {
  local got
  got="$(curl -s -o /dev/null -w '%{http_code}' --max-time 60 -b "$JAR" "$URL/api/auth/me")" || true
  [[ "$got" == "$1" ]] || fail "$2 (HTTP $got instead of $1)"
}

PROVIDER='{"name":"nobody","baseUrl":"http://127.0.0.1:9/v1","apiKey":"docker-test-key","narrationModel":"none"}'

# As on a new computer: neither the container nor its volume is there, and the README's first start makes both.
new_computer() {
  timeout "$COMMAND_TIME" docker rm -f "$NAME" >/dev/null
  timeout "$COMMAND_TIME" docker volume rm "$VOLUME" >/dev/null
  run "$FIRST_START"
  await_server
  expect_status 401 "a new server knows the old session"
}

mkdir "$HOST"
# Each code block with a Docker command, also an indented one: the line it is on and the command.
blocks="$(awk '
  /^[ \t]*(```|~~~)/ { inside = !inside; found = 0; next }
  inside && !found && /(^|[ \t;&|(])docker[ \t]/ { found = 1; print NR ": " $0 }' "$README")"
[[ "$(grep -c . <<< "$blocks")" == "$DOCKER_BLOCKS" ]] || fail "the README has not $DOCKER_BLOCKS code blocks with Docker commands, which this test runs, but:
$blocks"
FIRST_START="$(readme '### With Docker' 'docker run -d')"
DOCKER_HEADING='### Backup, restore and update with Docker'
COPY_BACKUPS="$(readme "$DOCKER_HEADING" 'cp -r /data/backups')"
RESTORE_KEYS="$(readme "$DOCKER_HEADING" 'cp -r /host/keys')"
UPDATE="$(readme "$DOCKER_HEADING" 'docker rm')"
pulled="$(sed -n 's/^docker pull //p' <<< "$UPDATE")"
started="$(sed -nE 's/^docker run .* //p' <<< "$UPDATE")"
[[ -n "$pulled" && "$pulled" == "$started" ]] || fail "the README's update pulls '$pulled' but starts '$started'"

echo "== the helper image"
timeout "$COMMAND_TIME" docker pull -q busybox || { sleep 10; timeout "$COMMAND_TIME" docker pull -q busybox; } || fail "busybox could not be pulled"

echo "== first start"
run "$FIRST_START"
await_server
curl -fsS --max-time 60 -c "$JAR" -H 'Content-Type: application/json' -d '{"username":"admin","password":"docker-test-password","uiLanguage":"en"}' \
  "$URL/api/auth/register" >"$WORK/me.json" || fail "the first user was not registered"
grep -q '"isAdmin":true' "$WORK/me.json" || fail "the first user is not an admin"

echo "== version and user"
api "$URL/api/admin/diagnostics" >"$WORK/diagnostics.json" || fail "the System page's data was not read"
# Up to the commit: "0.1.0+<commit>", whose + is written as \u002B here.
version="$(sed -nE 's/.*"version":"([^"\\+]+).*/\1/p' "$WORK/diagnostics.json")"
[[ "$version" == "$VERSION" ]] || fail "the server's version is '$version', expected $VERSION"
grep -q '"allPassed":true' "$WORK/diagnostics.json" || fail "the server's own checks failed: $(cat "$WORK/diagnostics.json")"
timeout "$QUERY_TIME" docker top "$NAME" -o pid,uid,args | tee "$WORK/top.txt" || fail "docker top failed or took longer than $QUERY_TIME s"
awk -v uid="$APP_UID" 'NR > 1 && $2 != uid { other = 1 } END { exit (NR != 2 || other) }' "$WORK/top.txt" || fail "the server does not run alone as user $APP_UID"

echo "== something to recognise"
create_adventure "Before the backup"
PROVIDER_ID="$(api -d "$PROVIDER" "$URL/api/admin/providers" | sed -E 's/^\{"id":([0-9]+).*/\1/')"
expect_key connection_failed

echo "== backup"
BACKUP="$(api -X POST "$URL/api/admin/backups" | sed -E 's/.*"name":"([^"]+)".*/\1/')"
run "$COPY_BACKUPS"
# "The same way, into another folder."
mkdir "$HOST/other"
run "cd other && ${COPY_BACKUPS//\/data\/backups/\/data\/keys}"
ls -lR "$HOST"
# "Put the backup file into the current folder", as the user who runs this.
cp "$HOST/backups/$BACKUP" "$HOST/" || fail "the copied backup cannot be read"
RESTORE="$(readme "$DOCKER_HEADING" 'cp /host/backup.db')"

echo "== restore over changed data"
create_adventure "After the backup"
api -X DELETE "$URL/api/admin/providers/$PROVIDER_ID" || fail "the provider was not deleted"
expect_adventures "Before the backup" "After the backup"
# A crash leaves the write-ahead log with these changes behind. The README deletes it, or they would come back over the restored file.
run "docker kill $NAME"
run "docker run --rm -v $VOLUME:/data busybox test -s /data/ghostquill.db-wal"
run "$RESTORE"
await_server
expect_status 200 "the session did not survive a restore that left the keys alone"
expect_adventures "Before the backup"
expect_key connection_failed

echo "== restore on a new computer, without the keys"
new_computer
run "$RESTORE"
await_server
expect_status 401 "the old session is valid without the keys"
cp "$JAR" "$WORK/old-cookies.txt"
api -c "$JAR" -d '{"username":"admin","password":"docker-test-password"}' "$URL/api/auth/login" >/dev/null || fail "the restored user cannot sign in"
expect_adventures "Before the backup"
expect_key api_key_unreadable
api -X PUT -d "$PROVIDER" "$URL/api/admin/providers/$PROVIDER_ID" >/dev/null || fail "the API key was not entered again"
expect_key connection_failed

echo "== restore on a new computer, with the keys"
cp "$WORK/old-cookies.txt" "$JAR"
new_computer
# "Run this before the start."
run "$(grep -v '^docker start' <<< "$RESTORE")"
# From the folder they were copied to: they belong to root, so moving them would take sudo, as the README says.
run "cd other && $RESTORE_KEYS"
run "$(grep '^docker start' <<< "$RESTORE")"
await_server
expect_status 200 "the old session is not valid with the keys"
expect_adventures "Before the backup"
expect_key connection_failed

echo "== update"
create_adventure "Before the update"
before="$(inspect '{{.Id}}')" || fail "docker inspect failed or took longer than $QUERY_TIME s"
run "$(grep -v '^docker pull ' <<< "$UPDATE")"
await_server
after="$(inspect '{{.Id}}')" || fail "docker inspect failed or took longer than $QUERY_TIME s"
[[ "$after" != "$before" ]] || fail "the container was not replaced"
expect_status 200 "the session did not survive the update"
expect_adventures "Before the backup" "Before the update"
expect_key connection_failed

echo "== stop"
run "docker stop $NAME"
[[ "$(inspect '{{.State.ExitCode}}')" == 0 ]] || fail "the server did not stop cleanly"
echo "docker ok"
