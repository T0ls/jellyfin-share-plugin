#!/usr/bin/env bash
# End-to-end test in throwaway containers: Jellyfin with this plugin and no reverse proxy, plus the sidecar
# built from a jellyfin-share checkout. Everything is removed at exit (set KEEP=1 to keep the work directory).
#
#   tests/e2e/run.sh
#
# With KEEP=1, $WORK/screenshots keeps the dialogs in both themes.
# Environment: SIDECAR_DIR (default ../jellyfin-share next to this repo), JELLYFIN_IMAGE (default
# jellyfin/jellyfin:12.4), PORT (default 18096), NO_BROWSER=1 to skip the headless Chrome test.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
HERE="$ROOT/tests/e2e"
SIDECAR_DIR=${SIDECAR_DIR:-$ROOT/../jellyfin-share}
JELLYFIN_IMAGE=${JELLYFIN_IMAGE:-jellyfin/jellyfin:12.4}
PORT=${PORT:-18096}
NAME=jfs-plugin-e2e
WORK=$(mktemp -d)
CHROME_PID=

cleanup() {
    [ -n "$CHROME_PID" ] && kill "$CHROME_PID" 2>/dev/null || true
    if [ "${status:-0}" != 0 ]; then
        echo "== Sidecar log (errors)"
        # The last frames and the exception of each traceback, and other errors.
        docker logs "$NAME-sidecar" 2>&1 | awk '
            /^Traceback/ { tb = 1; n = 0; next }
            tb && /^[^ ]/ { for (i = (n > 8 ? n - 8 : 0); i < n; i++) print buf[i]; print; print "--"; tb = 0; next }
            tb { buf[n++] = $0; next }
            / ERROR/ && !/Exception in ASGI application/ { print }' | tail -60 || true
    fi
    docker rm -f "$NAME-jellyfin" "$NAME-sidecar" >/dev/null 2>&1 || true
    docker network rm "$NAME" >/dev/null 2>&1 || true
    docker rmi "$NAME-sidecar" >/dev/null 2>&1 || true
    if [ -n "${KEEP:-}" ]; then echo "Work directory kept: $WORK"; else rm -rf "$WORK"; fi
}
trap cleanup EXIT

echo "== Building the plugin"
docker run --rm -v "$ROOT":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
    dotnet build Jellyfin.Plugin.JellyfinShare -c Release -v quiet -nologo >/dev/null
echo "== Building the sidecar from $SIDECAR_DIR"
docker build -q -t "$NAME-sidecar" "$SIDECAR_DIR" >/dev/null

mkdir -p "$WORK/config/plugins/JellyfinShare" "$WORK/cache" "$WORK/data" \
    "$WORK/media/alice/movies/Film (2020)" "$WORK/media/bob/movies"
head -c 200000 /dev/urandom > "$WORK/media/alice/movies/Film (2020)/Film (2020).mkv"
cp "$ROOT/Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll" "$WORK/config/plugins/JellyfinShare/"
TOKEN=$(python3 -I -c 'import secrets; print(secrets.token_hex(32))')

echo "== Starting $JELLYFIN_IMAGE on 127.0.0.1:$PORT"
docker network create "$NAME" >/dev/null
docker run -d --name "$NAME-jellyfin" --network "$NAME" --user "$(id -u):$(id -g)" \
    -p "127.0.0.1:$PORT:8096" -v "$WORK/config":/config:z -v "$WORK/cache":/cache:z \
    -v "$WORK/media":/media:ro,z "$JELLYFIN_IMAGE" >/dev/null
# /web/ answers while the server is still loading; the API only once it is ready.
for _ in $(seq 120); do curl -sf -o /dev/null "http://127.0.0.1:$PORT/System/Info/Public" && break; sleep 1; done
# Not grep -q: with pipefail, an early exit would fail docker logs with SIGPIPE.
docker logs "$NAME-jellyfin" 2>&1 | grep "Loaded plugin: Jellyfin Share" >/dev/null || { echo "The plugin did not load"; exit 1; }

E2E=(python3 -I "$HERE/e2e.py" --url "http://127.0.0.1:$PORT" --state "$WORK/state.json")
API_KEY=$("${E2E[@]}" setup --sidecar-url "http://$NAME-sidecar:8000" --token "$TOKEN")

echo "== Starting the sidecar"
docker run -d --name "$NAME-sidecar" --network "$NAME" --user "$(id -u):$(id -g)" \
    --read-only --cap-drop ALL --security-opt no-new-privileges:true \
    -e JELLYFIN_URL="http://$NAME-jellyfin:8096" -e JELLYFIN_API_KEY="$API_KEY" -e PLUGIN_TOKEN="$TOKEN" \
    -v "$WORK/data":/data:z -v "$WORK/media":/media:z "$NAME-sidecar" >/dev/null

status=0
"${E2E[@]}" test --media "$WORK/media" --sidecar-container "$NAME-sidecar" || status=1

CHROME=$(command -v google-chrome || command -v chromium || command -v chromium-browser || true)
if [ -z "${NO_BROWSER:-}" ] && [ -n "$CHROME" ] && command -v node >/dev/null; then
    echo "== Browser"
    "$CHROME" --headless=new --no-first-run --disable-gpu --remote-debugging-port=9333 \
        --user-data-dir="$WORK/chrome" about:blank >/dev/null 2>&1 &
    CHROME_PID=$!
    for _ in $(seq 40); do curl -sf -o /dev/null http://127.0.0.1:9333/json/version && break; sleep 0.25; done
    MOVIE=$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["movie"])' "$WORK/state.json")
    timeout 240 node "$HERE/browser.mjs" 9333 "http://localhost:$PORT" "$MOVIE" "$WORK/media" "$WORK/screenshots" || status=1
else
    echo "== Browser test skipped (needs Chrome or Chromium and Node.js)"
fi

[ "$status" = 0 ] && echo "== All end-to-end checks passed" || echo "== End-to-end checks FAILED"
exit "$status"
