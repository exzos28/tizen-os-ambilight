#!/usr/bin/env bash
# Renders the app icon from tv/ui/icon.svg with headless Chrome:
#   tv/ui/icon.png                   512 × 512, the launcher's icon on the TV's home screen
#   tv/service/shared/res/Service.png 117 × 117, the service's (not shown on the home screen)
# The TV manifests take one file each, at these sizes (other Tizen TV apps use 512 × 512).
#
# Usage: tv/scripts/render_icons.sh   (set CHROME to the browser binary if it isn't found)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
SVG="$ROOT/tv/ui/icon.svg"

if [ -z "${CHROME:-}" ]; then
  for c in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" google-chrome chromium chromium-browser; do
    if command -v "$c" >/dev/null 2>&1 || [ -x "$c" ]; then CHROME="$c"; break; fi
  done
fi
[ -n "${CHROME:-}" ] || { echo "Chrome not found: set CHROME" >&2; exit 1; }

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

render() {   # size, output
  printf '<!doctype html><html><body style="margin:0"><img src="file://%s" width="%s" height="%s" style="display:block"></body></html>' \
    "$SVG" "$1" "$1" > "$TMP/icon.html"
  "$CHROME" --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=1 \
    --allow-file-access-from-files --user-data-dir="$TMP/profile" --window-size="$1,$1" \
    --screenshot="$2" "file://$TMP/icon.html" >/dev/null 2>&1
  echo "wrote $2 ($1 × $1)"
}

render 512 "$ROOT/tv/ui/icon.png"
render 117 "$ROOT/tv/service/shared/res/Service.png"
