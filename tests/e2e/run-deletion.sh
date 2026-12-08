#!/usr/bin/env bash
# Deletion protection in throwaway containers: Jellyfin with WRITABLE media (not the recommended setup), the
# plugin, and the sidecar from a jellyfin-share checkout, once with LINK_MODE=symlink and once with hardlink.
# Deleting a symlink share in Jellyfin must be refused, so the owner's files stay; deleting a hardlink share
# only removes the recipient's copy. Everything is removed at exit (KEEP=1 keeps the work directories).
#
#   tests/e2e/run-deletion.sh
#
# Environment: SIDECAR_DIR (default ../jellyfin-share), JELLYFIN_IMAGE (default jellyfin/jellyfin:12.4),
# PORT (default 18096).
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
HERE="$ROOT/tests/e2e"
SIDECAR_DIR=${SIDECAR_DIR:-$ROOT/../jellyfin-share}
JELLYFIN_IMAGE=${JELLYFIN_IMAGE:-jellyfin/jellyfin:12.4}
PORT=${PORT:-18096}
NAME=jfs-plugin-e2e-deletion
WORKS=()

stop() {
    docker rm -f "$NAME-jellyfin" "$NAME-sidecar" >/dev/null 2>&1 || true
    docker network rm "$NAME" >/dev/null 2>&1 || true
}
cleanup() {
    stop
    docker rmi "$NAME-sidecar" >/dev/null 2>&1 || true
    for work in "${WORKS[@]}"; do
        if [ -n "${KEEP:-}" ]; then echo "Work directory kept: $work"; else rm -rf "$work"; fi
    done
}
trap cleanup EXIT

echo "== Building the plugin"
docker run --rm -v "$ROOT":/src:z -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
    dotnet build Jellyfin.Plugin.JellyfinShare -c Release -v quiet -nologo >/dev/null
echo "== Building the sidecar from $SIDECAR_DIR"
docker build -q -t "$NAME-sidecar" "$SIDECAR_DIR" >/dev/null

status=0
for mode in symlink hardlink; do
    echo "== LINK_MODE=$mode, media writable for Jellyfin"
    WORK=$(mktemp -d)
    WORKS+=("$WORK")
    mkdir -p "$WORK/config/plugins/JellyfinShare" "$WORK/cache" "$WORK/data" "$WORK/media/alice/movies/Film (2020)" \
        "$WORK/media/alice/shows/Show/Season 1" "$WORK/media/bob/movies" "$WORK/media/bob/shows"
    for file in "movies/Film (2020)/Film (2020).mkv" "shows/Show/Season 1/Show S01E01.mkv" "shows/Show/Season 1/Show S01E02.mkv"; do
        head -c 200000 /dev/urandom > "$WORK/media/alice/$file"
    done
    cp "$ROOT/Jellyfin.Plugin.JellyfinShare/bin/Release/net10.0/Jellyfin.Plugin.JellyfinShare.dll" "$WORK/config/plugins/JellyfinShare/"
    TOKEN=$(python3 -I -c 'import secrets; print(secrets.token_hex(32))')

    docker network create "$NAME" >/dev/null
    docker run -d --name "$NAME-jellyfin" --network "$NAME" --user "$(id -u):$(id -g)" \
        -p "127.0.0.1:$PORT:8096" -v "$WORK/config":/config:z -v "$WORK/cache":/cache:z \
        -v "$WORK/media":/media:z "$JELLYFIN_IMAGE" >/dev/null
    for _ in $(seq 120); do curl -sf -o /dev/null "http://127.0.0.1:$PORT/System/Info/Public" && break; sleep 1; done

    python3 -I "$HERE/deletion.py" "http://127.0.0.1:$PORT" "$WORK" "http://$NAME-sidecar:8000" "$TOKEN" "$mode" &
    CHECKS=$!
    for _ in $(seq 180); do [ -f "$WORK/apikey" ] && break; kill -0 "$CHECKS" 2>/dev/null || break; sleep 1; done
    if [ -f "$WORK/apikey" ]; then
        docker run -d --name "$NAME-sidecar" --network "$NAME" --user "$(id -u):$(id -g)" \
            --read-only --cap-drop ALL --security-opt no-new-privileges:true \
            -e JELLYFIN_URL="http://$NAME-jellyfin:8096" -e JELLYFIN_API_KEY="$(cat "$WORK/apikey")" \
            -e PLUGIN_TOKEN="$TOKEN" -e LINK_MODE="$mode" \
            -v "$WORK/data":/data:z -v "$WORK/media":/media:z "$NAME-sidecar" >/dev/null
    fi
    wait "$CHECKS" || status=1
    stop
done

[ "$status" = 0 ] && echo "== All deletion checks passed" || echo "== Deletion checks FAILED"
exit "$status"
