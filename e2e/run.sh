#!/usr/bin/env bash
# Jellyboost e2e entry point: run.sh [--image IMAGE] [--keep] [--only SPEC...] (e.g. --only smoke discover)
set -euo pipefail
cd "$(dirname "$0")"
E2E="$PWD"
KEEP=0
ONLY=()
while [ $# -gt 0 ]; do
  case "$1" in
    --image) export JB_IMAGE="$2"; shift 2 ;;
    --keep) KEEP=1; shift ;;
    --only) shift; while [ $# -gt 0 ] && [ "${1#--}" = "$1" ]; do ONLY+=("specs/$1.spec.ts"); shift; done ;;
    -h|--help) sed -n '2p' "$0"; exit 0 ;;
    *) echo "unknown arg $1" >&2; exit 2 ;;
  esac
done
export JB_IMAGE="${JB_IMAGE:-jellyfin/jellyfin:12.4}"
export JB_PORT="${JB_PORT:-8096}"
export JB_URL="http://localhost:$JB_PORT"
export JB_STUB_PORT="${JB_STUB_PORT:-8097}"
# fork runs turn the built-in archive on (LTS volume /archives, watched by the lts-watch sidecar); stock runs leave it off
if [ "${JB_FORK:-0}" = "1" ]; then export JB_LTS_ROOT="${JB_LTS_ROOT:-/archives}" COMPOSE_PROFILES=fork; else export JB_LTS_ROOT=""; fi
DC=(docker compose -f "$E2E/docker-compose.yml")
ART="$E2E/artifacts"
rm -rf "$ART" "$E2E/.cache/creds.json"; mkdir -p "$ART"

# expected version = tag of the image if it looks like a version, else 12.4.0; the server reports three parts,
# 12.x tags have two (12.4, 12.4-jb.N)
if [ -z "${JB_EXPECT_VERSION:-}" ]; then
  tag="${JB_IMAGE##*:}"; tag="${tag#v}"; tag="${tag%%-*}"
  if [[ "$tag" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then export JB_EXPECT_VERSION="$tag"
  elif [[ "$tag" =~ ^[0-9]+\.[0-9]+$ ]]; then export JB_EXPECT_VERSION="$tag.0"
  else export JB_EXPECT_VERSION="12.4.0"; fi
fi

status=0
cleanup() {
  if [ "$status" -ne 0 ]; then
    echo "FAILED: collecting logs into $ART"
    "${DC[@]}" logs --no-color > "$ART/container.log" 2>&1 || true
    [ -d "$E2E/tests/playwright-report" ] && cp -R "$E2E/tests/playwright-report" "$ART/playwright-report" || true
    [ -d "$E2E/tests/test-results" ] && cp -R "$E2E/tests/test-results" "$ART/test-results" || true
  fi
  if [ "$KEEP" -eq 1 ]; then echo "--keep: leaving stack running at $JB_URL"; else "${DC[@]}" down -v --remove-orphans >/dev/null 2>&1 || true; fi
}
trap 'status=$?; cleanup; exit $status' EXIT

echo "== image: $JB_IMAGE (expect version $JB_EXPECT_VERSION)"
echo "== generate media"; bash "$E2E/media/generate.sh"
echo "== compose up"; "${DC[@]}" down -v --remove-orphans >/dev/null 2>&1 || true
"${DC[@]}" up -d
echo "== bootstrap"; node "$E2E/scripts/bootstrap.mjs"
if [ "${JB_FORK:-0}" = "1" ]; then
  echo "== discover setup (stub)"; node "$E2E/scripts/discover-setup.mjs"
  echo "== archive setup (mover options, restart)"; node "$E2E/scripts/archive-setup.mjs"
fi
echo "== playwright"
cd "$E2E/tests"
if [ ! -d node_modules ]; then npm ci 2>/dev/null || npm install; fi
npx playwright install ${CI:+--with-deps} chromium
npx playwright test ${ONLY[@]+"${ONLY[@]}"}
echo "== plugin compat"; node "$E2E/scripts/plugin-compat.mjs"
echo "ALL E2E PASSED"
