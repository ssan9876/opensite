#!/bin/bash
# Starts a throwaway server from the debug build, runs the browser test against it, then stops it.
# usage: run-local.sh <work folder>
W=$1; P=${PORT:-8653}; rm -rf "$W/data" "$W/content" "$W/backup" "$W/agent"; mkdir -p "$W"; cd "$(dirname "$0")"
OPENSITE_DATA="$W/data" OPENSITE_PORT=$P ../../src/OpenSite.Server/bin/Debug/net10.0/opensite-server run > "$W/server.log" 2>&1 & PID=$!
trap 'kill $PID' EXIT
for i in $(seq 30); do [ -f "$W/data/setup-token.txt" ] && curl -sk https://localhost:$P/api/setup/state >/dev/null && break; sleep 0.5; done
URL=https://localhost:$P SETUP_TOKEN=$(tr -d '\r\n' < "$W/data/setup-token.txt") WORK="$W" SHOTS="$W/shots" CONTENT="${CONTENT:-$W/content}" node console.mjs; R=$?
grep -iE '^(fail|crit)|exception' "$W/server.log" && R=1
exit $R
