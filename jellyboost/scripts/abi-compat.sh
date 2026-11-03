#!/usr/bin/env bash
# Jellyboost plugin-ABI check: compares the plugin-facing assemblies of two build outputs with
# Microsoft.DotNet.ApiCompat.Tool (the same tool and assembly list as upstream's ci-compat.yml).
# Removed or changed public API fails the check; additions are allowed.
#
# Usage: abi-compat.sh <base-build-dir> <head-build-dir> [summary.md]
#   (build dirs come from `dotnet build Jellyfin.Server -c Release -o <dir>`; needs `apicompat` on PATH)
# JELLYBOOST: this file is Jellyboost-owned; it is never merged from upstream.
set -euo pipefail

BASE_DIR="${1:?base build dir}" HEAD_DIR="${2:?head build dir}" SUMMARY="${3:-/dev/null}"
ASSEMBLIES=(
  Jellyfin.Data.dll
  MediaBrowser.Common.dll
  MediaBrowser.Controller.dll
  MediaBrowser.Model.dll
  Emby.Naming.dll
  Jellyfin.Extensions.dll
  Jellyfin.MediaEncoding.Keyframes.dll
  Jellyfin.Database.Implementations.dll
)
OK_MSG="APICompat ran successfully without finding any breaking changes."

failed=0
{
  echo "## Plugin ABI compatibility"
  echo
  echo "| Assembly | Result |"
  echo "|---|---|"
} >>"$SUMMARY"
details=""
for dll in "${ASSEMBLIES[@]}"; do
  for d in "$BASE_DIR" "$HEAD_DIR"; do
    [[ -f "$d/$dll" ]] || { echo "missing $d/$dll" >&2; exit 2; }
  done
  rc=0
  out="$(apicompat --left "$BASE_DIR/$dll" --right "$HEAD_DIR/$dll" 2>&1)" || rc=$?
  if [[ "$rc" -eq 0 && "$out" == *"$OK_MSG"* ]]; then
    echo "ok       $dll"
    echo "| \`$dll\` | no breaking changes |" >>"$SUMMARY"
  else
    failed=1
    echo "BREAKING $dll (exit $rc)"
    echo "$out"
    echo "| \`$dll\` | :x: breaking changes |" >>"$SUMMARY"
    details+=$'\n'"### $dll"$'\n\n```\n'"$out"$'\n```\n'
  fi
done
[[ -z "$details" ]] || printf '%s' "$details" >>"$SUMMARY"
if [[ "$failed" -ne 0 ]]; then
  echo "Plugin ABI check FAILED: breaking changes against the upstream baseline." >&2
  exit 1
fi
echo "Plugin ABI check passed."
