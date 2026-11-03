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

# ---- archive media (fork only): longer clips so there is something to stream/transcode for a few seconds -------------
if [ "${JB_FORK:-0}" = "1" ]; then
  gen_long() { # path freq seconds [extra video args...]
    local rel="$1" freq="$2" secs="$3" dest; shift 3
    if [ -n "${REMOTE:-}" ]; then dest="/out/$rel"; else dest="$OUT/$rel"; fi
    if [ -s "$OUT/$rel" ]; then return; fi
    mkdir -p "$(dirname "$OUT/$rel")"
    "${FF[@]}" -hide_banner -loglevel error -y \
      -f lavfi -i "testsrc=duration=$secs:size=320x240:rate=24" \
      -f lavfi -i "sine=frequency=$freq:duration=$secs" \
      -c:v libx264 -preset ultrafast -pix_fmt yuv420p -g 24 "$@" \
      -c:a aac -b:a 48k -shortest "$dest"
    echo "generated $rel"
  }
  SRT_TEXT() { printf '1\n00:00:01,000 --> 00:00:05,000\n%s one\n\n2\n00:00:06,000 --> 00:00:10,000\n%s two\n\n' "$1" "$1"; }
  AM="ArchiveMovies/Arch Movie A (2020)"
  mkdir -p "$OUT/$AM"
  SRT_TEXT "External subtitle" > "$OUT/$AM/Arch Movie A (2020).en.srt"
  SRT_TEXT "Embedded subtitle" > "$OUT/.embedded.srt"
  if [ ! -s "$OUT/$AM/Arch Movie A (2020).mkv" ]; then
    if [ -n "${REMOTE:-}" ]; then SUB=/out/.embedded.srt; DEST="/out/$AM/Arch Movie A (2020).mkv"; else SUB="$OUT/.embedded.srt"; DEST="$OUT/$AM/Arch Movie A (2020).mkv"; fi
    "${FF[@]}" -hide_banner -loglevel error -y \
      -f lavfi -i "testsrc=duration=45:size=320x240:rate=24" -f lavfi -i "sine=frequency=440:duration=45" -i "$SUB" \
      -map 0:v -map 1:a -map 2:s -c:v libx264 -preset ultrafast -crf 32 -pix_fmt yuv420p -g 24 \
      -c:a aac -b:a 48k -c:s srt -metadata:s:s:0 language=eng -metadata:s:s:0 title=Embedded -shortest "$DEST"
    echo "generated $AM mkv (with embedded subtitle)"
  fi
  rm -f "$OUT/.embedded.srt"
  gen_long "ArchiveMovies/Arch Movie B (2021)/Arch Movie B (2021).mkv" 480 30 -crf 32
  gen_long "ArchiveMovies/Arch Movie D (2023)/Arch Movie D (2023).mkv" 560 30 -crf 32
  # the large ones (C and E): constant 4 Mbit/s so the file is ~22 MB and a throttled restore (1 MB/s) takes a good while
  gen_long "ArchiveMovies/Arch Movie C (2022)/Arch Movie C (2022).mkv" 500 45 -b:v 4M -minrate 4M -maxrate 4M -bufsize 2M -x264-params nal-hrd=cbr:force-cfr=1
  gen_long "ArchiveMovies/Arch Movie E (2024)/Arch Movie E (2024).mkv" 520 45 -b:v 4M -minrate 4M -maxrate 4M -bufsize 2M -x264-params nal-hrd=cbr:force-cfr=1
  # local artwork next to the media (the archive copies it into the item's internal metadata folder before moving the file)
  poster() { # path color
    if [ -s "$OUT/$1" ]; then return; fi
    if [ -n "${REMOTE:-}" ]; then dest="/out/$1"; else dest="$OUT/$1"; fi
    "${FF[@]}" -hide_banner -loglevel error -y -f lavfi -i "color=c=$2:size=200x300" -frames:v 1 "$dest"
    echo "generated $1"
  }
  poster "ArchiveMovies/Arch Movie A (2020)/poster.jpg" red
  mkdir -p "$OUT/ArchiveShows/Arch Show (2015)"
  poster "ArchiveShows/Arch Show (2015)/poster.jpg" blue
  for s in 1 2; do for e in 1 2 3; do
    gen_long "ArchiveShows/Arch Show (2015)/Season 0$s/Arch Show S0${s}E0${e}.mkv" "$((600 + s * 50 + e * 10))" 30 -crf 32
  done; done
fi
du -sh "$OUT"
