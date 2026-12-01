#!/usr/bin/env bash
# Builds the Folio demo reel. Every frame is an HTML page rendered by Folio's headless renderer (the RenderTests
# `hero` command, which runs page scripts on the native engine with the pinned library cache).
#
# usage: tools/demo-reel/make-reel.sh [OUTDIR]        (default: artifacts/demo-reel)
#        JOBS=8 tools/demo-reel/make-reel.sh          (parallel renders; default: number of cores)
#        FRAMES=0,1,2 tools/demo-reel/make-reel.sh    (only these frames: a quick smoke test)
#
# Rendering is incremental: frames whose PNG is newer than their page are skipped, so a rerun after an edit
# renders only what changed.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
OUT=$(realpath -m "${1:-$ROOT/artifacts/demo-reel}")
JOBS=${JOBS:-$(nproc)}
DLL=$ROOT/tests/Folio.RenderTests/bin/Release/net10.0/Folio.RenderTests.dll
mkdir -p "$OUT/frames"

echo "== build"
dotnet build "$ROOT/tests/Folio.RenderTests" -c Release -v quiet -nologo

echo "== pages"
ffmpeg -loglevel error -y -i "$ROOT/docs/assets/folio-logo.png" -vf scale=360:360 -q:v 3 "$OUT/logo.jpg"
REEL_LOGO="$OUT/logo.jpg" python3 "$ROOT/tools/demo-reel/gen.py" "$OUT/frames" ${FRAMES:+--frames "$FRAMES"}

echo "== frames ($JOBS at a time)"
cd "$ROOT" # the renderer finds the bundled fonts and the library cache from the repository
for h in "$OUT"/frames/*.html; do [ "${h%.html}.png" -nt "$h" ] || echo "$h"; done |
  xargs -r -P "$JOBS" -I{} sh -c \
    'dotnet "$0" hero "$1" "${1%.html}.png" 1920 | grep "^diagnostic:" | grep -v FeatureRouted | sed "s|^|$(basename "$1"): |" || true' \
    "$DLL" {}

echo "== score"
python3 "$ROOT/tools/demo-reel/music.py" "$OUT/score.wav"

echo "== encode"
# Static dither (noise without the temporal flag) keeps the dark gradients from banding without costing bitrate.
ffmpeg -loglevel error -y -framerate 30 -i "$OUT/frames/f%05d.png" -i "$OUT/score.wav" \
  -vf "noise=alls=2:allf=u,format=yuv420p" \
  -c:v libx264 -preset slow -crf 18 -tune film -x264-params aq-mode=3:aq-strength=0.9 -profile:v high -level 4.2 \
  -colorspace bt709 -color_primaries bt709 -color_trc bt709 \
  -af "loudnorm=I=-16:TP=-1.5:LRA=11" -c:a aac -b:a 192k -ar 48000 -shortest -movflags +faststart \
  "$OUT/folio-reel.mp4"
echo "wrote $OUT/folio-reel.mp4"
