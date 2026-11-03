#!/usr/bin/env bash
# Generates a tiny synthetic library into e2e/.cache/media (idempotent).
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="${JB_MEDIA_DIR:-$HERE/../.cache/media}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

if command -v ffmpeg >/dev/null 2>&1; then
  FF=(ffmpeg)
else
  FF=(docker run --rm -v "$OUT:/out" --entrypoint ffmpeg linuxserver/ffmpeg:latest)
  REMOTE=1
fi

gen() { # path freq
  local rel="$1" freq="$2" dest
  if [ -n "${REMOTE:-}" ]; then dest="/out/$rel"; else dest="$OUT/$rel"; fi
  if [ -s "$OUT/$rel" ]; then return; fi
  mkdir -p "$(dirname "$OUT/$rel")"
  "${FF[@]}" -hide_banner -loglevel error -y \
    -f lavfi -i "testsrc=duration=10:size=320x240:rate=24" \
    -f lavfi -i "sine=frequency=$freq:duration=10" \
    -c:v libx264 -preset ultrafast -crf 32 -pix_fmt yuv420p -g 24 \
    -c:a aac -b:a 48k -shortest "$dest"
  echo "generated $rel"
}

gen "Movies/Test Movie A (2001)/Test Movie A (2001).mkv" 440
gen "Movies/Test Movie B (2002)/Test Movie B (2002).mkv" 520
gen "Shows/Test Show (2010)/Season 01/Test Show S01E01.mkv" 300
gen "Shows/Test Show (2010)/Season 01/Test Show S01E02.mkv" 350
gen "Shows/Test Show (2010)/Season 02/Test Show S02E01.mkv" 400
gen "Shows/Test Show (2010)/Season 02/Test Show S02E02.mkv" 450
du -sh "$OUT"
