#!/usr/bin/env bash
# End-to-end test of library ownership settings in throwaway containers: Jellyfin with this plugin and
# fake_sidecar.py, which implements the library routes of the plugin API on fixed data. It covers the plugin
# side until the sidecar serves the routes. Everything is removed at exit (set KEEP=1 to keep the work
# directory, with a screenshot of the settings page).
#
#   tests/e2e/run-libraries.sh
#
# Environment: JELLYFIN_IMAGE (default jellyfin/jellyfin:12.4), PORT (default 18096), NO_BROWSER=1 to skip
# the headless Chrome test.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
HERE="$ROOT/tests/e2e"
JELLYFIN_IMAGE=${JELLYFIN_IMAGE:-jellyfin/jellyfin:12.4}
PORT=${PORT:-18096}
NAME=jfs-plugin-e2e
WORK=$(mktemp -d)
CHROME_PID=

cleanup() {
    [ -n "$CHROME_PID" ] && kill "$CHROME_PID" 2>/dev/null || true
    docker rm -f "$NAME-jellyfin" "$NAME-fake-sidecar" >/dev/null 2>&1 || true
    docker network rm "$NAME" >/dev/null 2>&1 || true
    if [ -n "${KEEP:-}" ]; then echo "Work directory kept: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

echo "== Building the plugin"
docker run --rm -v "$ROOT":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
    dotnet build Jellyfin.Plugin.JellyfinShare -c Release -v quiet -nologo >/dev/null

mkdir -p "$WORK/config/plugins/JellyfinShare" "$WORK/cache"
cp "$ROOT/Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll" "$WORK/config/plugins/JellyfinShare/"
TOKEN=$(python3 -I -c 'import secrets; print(secrets.token_hex(32))')

echo "== Starting the fake sidecar and $JELLYFIN_IMAGE on 127.0.0.1:$PORT"
docker network create "$NAME" >/dev/null
docker run -d --name "$NAME-fake-sidecar" --network "$NAME" --user "$(id -u):$(id -g)" --read-only \
    -v "$HERE/fake_sidecar.py":/fake_sidecar.py:ro,z python:3.12-alpine \
    python3 -I /fake_sidecar.py 8000 "$TOKEN" >/dev/null
docker run -d --name "$NAME-jellyfin" --network "$NAME" --user "$(id -u):$(id -g)" \
    -p "127.0.0.1:$PORT:8096" -v "$WORK/config":/config:z -v "$WORK/cache":/cache:z "$JELLYFIN_IMAGE" >/dev/null
for _ in $(seq 120); do curl -sf -o /dev/null "http://127.0.0.1:$PORT/System/Info/Public" && break; sleep 1; done
docker logs "$NAME-jellyfin" 2>&1 | grep "Loaded plugin: Jellyfin Share" >/dev/null || { echo "The plugin did not load"; exit 1; }

LIB=(python3 -I "$HERE/libraries.py" --url "http://127.0.0.1:$PORT" --state "$WORK/state.json")
"${LIB[@]}" setup --sidecar-url "http://$NAME-fake-sidecar:8000" --token "$TOKEN"

status=0
"${LIB[@]}" test --sidecar-container "$NAME-fake-sidecar" || status=1

CHROME=$(command -v google-chrome || command -v chromium || command -v chromium-browser || true)
if [ -z "${NO_BROWSER:-}" ] && [ -n "$CHROME" ] && command -v node >/dev/null; then
    echo "== Browser"
    "$CHROME" --headless=new --no-first-run --disable-gpu --remote-debugging-port=9333 \
        --user-data-dir="$WORK/chrome" about:blank >/dev/null 2>&1 &
    CHROME_PID=$!
    for _ in $(seq 40); do curl -sf -o /dev/null http://127.0.0.1:9333/json/version && break; sleep 0.25; done
    timeout 180 node "$HERE/libraries.mjs" 9333 "http://localhost:$PORT" "$NAME-fake-sidecar" "$WORK/settings-page.png" || status=1
else
    echo "== Browser test skipped (needs Chrome or Chromium and Node.js)"
fi

[ "$status" = 0 ] && echo "== All library settings checks passed" || echo "== Library settings checks FAILED"
exit "$status"
