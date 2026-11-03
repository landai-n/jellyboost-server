#!/usr/bin/env bash
# Jellyboost patch-surface report (markdown). Identical in jellyboost-server and jellyboost-web.
#
# Usage: patch-surface.sh [--base <upstream-tag-or-ref>] [--head <ref>] [--kind server|web] [--strict]
#   --base    default: newest stable upstream tag (vX.Y.Z) merged into HEAD
#   --head    default: the working tree (tracked changes + untracked files); give a ref to compare committed state
#   --kind    default: auto-detected (Jellyfin.sln => server, package.json => web)
#   --strict  exit 1 if there are warnings
# Lists files changed vs the base OUTSIDE Jellyboost-owned paths, with +/- counts, the total, the number of
# `JELLYBOOST:` markers in upstream files, and warns about hunks in upstream files lacking a marker
# (files that cannot hold comments - *.json, *.lock, *.svg, *.png - are listed but never warned about).
# JELLYBOOST: this file is Jellyboost-owned; it is never merged from upstream.
set -euo pipefail

BASE="" HEAD_REF="" KIND="" STRICT=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --base) BASE="${2:-}"; shift ;;
    --head) HEAD_REF="${2:-}"; shift ;;
    --kind) KIND="${2:-}"; shift ;;
    --strict) STRICT=1 ;;
    -h | --help) sed -n "2,11p" "${BASH_SOURCE[0]}"; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
  shift
done

cd "$(git rev-parse --show-toplevel)"

if [[ -z "$KIND" ]]; then
  if [[ -f Jellyfin.sln ]]; then KIND=server; elif [[ -f package.json ]]; then KIND=web; else
    echo "cannot detect repo kind; pass --kind" >&2; exit 2
  fi
fi
case "$KIND" in
  server) JB_RE='^(jellyboost/|src/Jellyboost\.|tests/Jellyboost\.|e2e/|\.github/|scripts/jellyboost/)' ;;
  web) JB_RE='^(src/themes/jellyboost|src/apps/jellyboost/|src/jellyboost/|\.github/|scripts/jellyboost/)' ;;
  *) echo "bad --kind: $KIND" >&2; exit 2 ;;
esac

if [[ -z "$BASE" ]]; then
  BASE="$(git tag --merged HEAD --list 'v*' | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | sort -V | tail -n 1 || true)"
  [[ -n "$BASE" ]] || { echo "no upstream stable tag merged into HEAD; pass --base" >&2; exit 2; }
fi
git rev-parse -q --verify "$BASE^{commit}" >/dev/null || { echo "unknown base: $BASE" >&2; exit 2; }

TARGET=("$BASE")
[[ -n "$HEAD_REF" ]] && TARGET=("$BASE" "$HEAD_REF")
GD=(git -c core.quotepath=false diff --no-renames)

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

# path<TAB>added<TAB>deleted   (binary files report "-")
"${GD[@]}" --numstat "${TARGET[@]}" | awk -F'\t' '{print $3 "\t" $1 "\t" $2}' >"$tmp/all"
if [[ -z "$HEAD_REF" ]]; then
  while IFS= read -r f; do
    [[ -f "$f" ]] || continue
    printf '%s\t%s\t0\n' "$f" "$(wc -l <"$f" | tr -d ' ')" >>"$tmp/all"
    echo "$f" >>"$tmp/untracked"
  done < <(git ls-files --others --exclude-standard)
fi
touch "$tmp/untracked"
grep -Ev -e "$JB_RE" "$tmp/all" 2>/dev/null | sort >"$tmp/upstream" || true
# the above matches against the whole line, whose first field is the path, so anchoring works
n_files=$(wc -l <"$tmp/upstream" | tr -d ' ')
read -r tot_add tot_del < <(awk -F'\t' '{if($2!="-")a+=$2; if($3!="-")d+=$3} END{print a+0, d+0}' "$tmp/upstream")

# JELLYBOOST: markers present in upstream-owned files
markers=0
while IFS= read -r f; do
  [[ -f "$f" ]] || continue
  [[ "$f" =~ $JB_RE ]] && continue
  c=$(grep -c 'JELLYBOOST:' "$f" 2>/dev/null || true)
  markers=$((markers + ${c:-0}))
done < <({ git grep -I -l 'JELLYBOOST:' ; git ls-files --others --exclude-standard | xargs grep -I -l 'JELLYBOOST:' 2>/dev/null; } 2>/dev/null | sort -u)

# Warnings: hunks (with 3 lines of context) in changed upstream files with no JELLYBOOST: marker in
# context/added lines. Files deleted outright cannot carry a marker and are skipped, as are file types that
# cannot hold comments (see NOMARK_RE); those are still listed in the table above.
NOMARK_RE='(^|/)package-lock\.json$|\.(json|lock|svg|png)$'
"${GD[@]}" -U3 "${TARGET[@]}" | awk -v re="$JB_RE" -v nomark="$NOMARK_RE" '
  function flush() { if (inhunk && !seen && !skip) print path "\t" hdr; inhunk = 0 }
  /^diff --git / { flush(); s = substr($0, 12); L = (length(s) - 5) / 2; path = substr(s, 3, L)
                   skip = (path ~ re || path ~ nomark); seen = 0; hdr = ""; inhunk = 0; next }
  /^deleted file mode/ { skip = 1; next }
  /^Binary files / { if (!skip) print path "\t(binary file changed)"; next }
  /^@@/ { flush(); inhunk = 1; seen = 0; hdr = $0; next }
  inhunk && !/^-/ && /JELLYBOOST:/ { seen = 1 }
  END { flush() }' >"$tmp/warn"
# untracked (new) upstream-path files: marker anywhere in the file counts
if [[ -s "$tmp/untracked" ]]; then
  while IFS= read -r f; do
    [[ "$f" =~ $JB_RE || "$f" =~ $NOMARK_RE ]] && continue
    grep -qI 'JELLYBOOST:' "$f" 2>/dev/null || printf '%s\t(new untracked file)\n' "$f" >>"$tmp/warn"
  done <"$tmp/untracked"
fi
n_warn=$(wc -l <"$tmp/warn" | tr -d ' ')

head_label="${HEAD_REF:-working tree}"
echo "## Jellyboost patch surface"
echo
echo "Base: \`$BASE\` ($(git rev-parse --short "$BASE^{commit}")), compared with: $head_label ($KIND repo)."
echo
if ((n_files == 0)); then
  echo "No changes to upstream files outside Jellyboost paths."
else
  echo "### Upstream files changed ($n_files)"
  echo
  echo "| File | + | - |"
  echo "|---|---:|---:|"
  awk -F'\t' '{printf "| `%s` | %s | %s |\n", $1, $2, $3}' "$tmp/upstream"
fi
echo
echo "**Total:** $n_files upstream file(s) changed, +$tot_add / -$tot_del lines."
echo
echo "**\`JELLYBOOST:\` markers in upstream files:** $markers"
echo
if ((n_warn > 0)); then
  echo "### Warnings ($n_warn)"
  echo
  echo "Upstream-file changes without a nearby \`JELLYBOOST:\` marker in the diff hunk:"
  echo
  awk -F'\t' '{printf "- :warning: `%s` %s\n", $1, ($2 ~ /^@@/ ? "`" $2 "`" : $2)}' "$tmp/warn"
else
  echo "No unmarked upstream changes."
fi
((STRICT && n_warn > 0)) && exit 1
exit 0
