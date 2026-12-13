#!/bin/bash
# Checks that the chat stays where the reader left it, by drawing the real message list in a hidden window. Needs no server or model.
#
#   scripts/ui-test/run.sh
set -eu
HERE="$(cd "$(dirname "$0")" && pwd)"; SERVER="$(cd "$HERE/../.." && pwd)"; OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
"$SERVER/ARI.UI/node_modules/.bin/esbuild" "$HERE/scroll.tsx" --bundle --format=iife --jsx=automatic --outfile="$OUT/test.js" --log-level=error \
  --alias:react="$SERVER/ARI.UI/node_modules/react" --alias:react-dom="$SERVER/ARI.UI/node_modules/react-dom"
cp "$SERVER/ARI.UI/src/styles/app.css" "$OUT/app.css"
echo '<!doctype html><meta charset="utf-8"><link rel="stylesheet" href="app.css"><div id="main" class="active"></div><script src="test.js"></script>' > "$OUT/index.html"
"$SERVER/ARI.Console/node_modules/.bin/electron" "$HERE/window.cjs" "$OUT/index.html"
