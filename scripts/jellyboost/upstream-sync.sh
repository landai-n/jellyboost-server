#!/usr/bin/env bash
# Jellyboost upstream sync. Identical in jellyboost-server and jellyboost-web.
#
# Usage:
#   upstream-sync.sh [sync]  [--tag vX.Y.Z] [--dry-run]   merge newest stable upstream tag into sync/<tag>, open PR
#   upstream-sync.sh canary  [--dry-run]                   merge upstream master into canary/<date>, update tracking issue
#   upstream-sync.sh fix-gate --branch B [--sha S] [--dry-run]
#                                                          decide whether the CI-fix agent may run (max 2 attempts)
#
# Environment: GH_TOKEN (PAT/app token able to push, open PRs, push workflow files), UPSTREAM_URL (added as remote
# if `upstream` does not exist), GITHUB_OUTPUT (optional), GITHUB_REPOSITORY, GITHUB_SERVER_URL, GITHUB_RUN_ID.
# JB_DRY_RUN=true is equivalent to --dry-run. Dry run never pushes, never writes to GitHub, never touches the
# working tree (conflict detection uses `git merge-tree`).
# JELLYBOOST: this file is Jellyboost-owned; it is never merged from upstream.
# shellcheck disable=SC2001,SC2016
set -euo pipefail

MODE=sync
case "${1:-}" in sync | canary | fix-gate) MODE=$1; shift ;; esac

DRY=0
[[ "${JB_DRY_RUN:-}" == "true" ]] && DRY=1
TAG=""
BRANCH_ARG=""
SHA_ARG=""
BASE_BRANCH="${BASE_BRANCH:-main}"
UPSTREAM_REMOTE="${UPSTREAM_REMOTE:-upstream}"
UPSTREAM_BRANCH="${UPSTREAM_BRANCH:-master}"
UPSTREAM_URL="${UPSTREAM_URL:-}"
MAX_FIX_ATTEMPTS=2
CANARY_KEEP=4
CANARY_ISSUE_TITLE="Upstream canary report"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dry-run) DRY=1 ;;
    --tag) TAG="${2:-}"; shift ;;
    --branch) BRANCH_ARG="${2:-}"; shift ;;
    --sha) SHA_ARG="${2:-}"; shift ;;
    --base-branch) BASE_BRANCH="${2:-}"; shift ;;
    --upstream-url) UPSTREAM_URL="${2:-}"; shift ;;
    --upstream-branch) UPSTREAM_BRANCH="${2:-}"; shift ;;
    -h | --help) sed -n '2,15p' "${BASH_SOURCE[0]}"; exit 0 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
  shift
done

log() { printf '[upstream-sync] %s\n' "$*" >&2; }
die() { printf '[upstream-sync] ERROR: %s\n' "$*" >&2; exit 1; }
# Run a mutating command, or only print it in dry-run mode.
act() {
  if ((DRY)); then printf '[dry-run] would run: %s\n' "$*" >&2; else "$@"; fi
}
out() { # step output
  if [[ -n "${GITHUB_OUTPUT:-}" ]]; then printf '%s=%s\n' "$1" "$2" >>"$GITHUB_OUTPUT"; fi
  printf '[output] %s=%s\n' "$1" "$2" >&2
}

STABLE_RE='^v[0-9]+\.[0-9]+(\.[0-9]+)?$' # stable only: no -rc / -beta / suffixes; 12.x tags have two parts (v12.4)

setup_git() {
  git config user.name >/dev/null 2>&1 || git config user.name "jellyboost-sync-bot"
  git config user.email >/dev/null 2>&1 || git config user.email "jellyboost-sync-bot@users.noreply.github.com"
  if ! git remote get-url "$UPSTREAM_REMOTE" >/dev/null 2>&1; then
    [[ -n "$UPSTREAM_URL" ]] || die "remote '$UPSTREAM_REMOTE' missing and UPSTREAM_URL not set"
    git remote add "$UPSTREAM_REMOTE" "$UPSTREAM_URL"
  fi
  git rev-parse --verify -q "refs/heads/$BASE_BRANCH" >/dev/null || die "local branch '$BASE_BRANCH' not found"
}

upstream_web_url() {
  local u
  u="$(git remote get-url "$UPSTREAM_REMOTE")"
  u="${u%.git}"
  u="${u/git@github.com:/https:\/\/github.com\/}"
  printf '%s' "$u"
}

fetch_upstream() {
  log "fetching tags and branches from $UPSTREAM_REMOTE"
  git fetch --quiet --force --tags "$UPSTREAM_REMOTE"
}

# Newest stable tag on the upstream remote (semver sort, prereleases excluded).
latest_stable_tag() {
  git ls-remote --tags --refs "$UPSTREAM_REMOTE" |
    awk '{sub("refs/tags/","",$2); print $2}' |
    grep -E "$STABLE_RE" | sort -V | tail -n 1
}

# Newest stable upstream tag already merged into the given ref.
newest_merged_tag() {
  git tag --merged "$1" --list 'v*' | grep -E "$STABLE_RE" | sort -V | tail -n 1 || true
}

# Prints conflicted paths (one per line) for a trial merge of $1 into $BASE_BRANCH; returns 1 if conflicts.
trial_merge_conflicts() {
  local res rc=0
  res="$(git merge-tree --write-tree --name-only --no-messages "$BASE_BRANCH" "$1" 2>&1)" || rc=$?
  if ((rc == 1)); then
    printf '%s\n' "$res" | tail -n +2 | sed '/^$/,$d'
    return 1
  elif ((rc != 0)); then
    die "git merge-tree failed: $res"
  fi
  return 0
}

ensure_labels() {
  local spec name color desc
  for spec in \
    "upstream-sync|0e8a16|Automated upstream sync" \
    "conflicts|d93f0b|Merge has unresolved conflicts" \
    "agent-resolved-needs-review|fbca04|Conflicts were resolved by an agent; human review required" \
    "ci-fix-attempt-1|c5def5|CI-fix agent attempt 1 started" \
    "ci-fix-attempt-2|c5def5|CI-fix agent attempt 2 started" \
    "needs-human|b60205|Automation gave up; a human must take over" \
    "upstream-canary|5319e7|Upstream master canary report"; do
    IFS='|' read -r name color desc <<<"$spec"
    act gh label create "$name" --color "$color" --description "$desc" --force >/dev/null
  done
}

patch_surface() { # $1 = base tag
  if [[ -x "$SCRIPT_DIR/patch-surface.sh" ]]; then
    "$SCRIPT_DIR/patch-surface.sh" --base "$1" || echo "_patch-surface report failed_"
  else
    echo "_patch-surface.sh not found_"
  fi
}

# ---------------------------------------------------------------------------------------------------------------
do_sync() {
  setup_git
  fetch_upstream
  local latest tag branch prev web conflicts_list=""
  latest="$(latest_stable_tag)"
  [[ -n "$latest" ]] || die "no stable upstream tag found"
  tag="${TAG:-$latest}"
  git rev-parse -q --verify "refs/tags/$tag^{commit}" >/dev/null || die "tag '$tag' not found upstream"
  log "newest stable upstream tag: $latest${TAG:+ (override: $TAG)}"

  if git merge-base --is-ancestor "$tag" "$BASE_BRANCH"; then
    log "$BASE_BRANCH already contains $tag; nothing to do"
    out synced false
    return 0
  fi
  branch="sync/$tag"
  if git ls-remote --exit-code --heads origin "$branch" >/dev/null 2>&1; then
    log "branch $branch already exists on origin; nothing to do (delete it to retry)"
    out synced false
    return 0
  fi
  prev="$(newest_merged_tag "$BASE_BRANCH")"
  web="$(upstream_web_url)"
  log "would merge $tag into $branch (previously merged: ${prev:-none})"

  if ((DRY)); then
    if conflicts_list="$(trial_merge_conflicts "$tag")"; then
      log "[dry-run] trial merge of $tag into $BASE_BRANCH: CLEAN"
      echo "[dry-run] would: create branch $branch from $BASE_BRANCH, git merge --no-ff $tag, push, open PR to $BASE_BRANCH" >&2
    else
      log "[dry-run] trial merge of $tag into $BASE_BRANCH: CONFLICTS in $(wc -l <<<"$conflicts_list" | tr -d ' ') file(s):"
      sed 's/^/    /' <<<"$conflicts_list" >&2
      echo "[dry-run] would: commit conflict markers on $branch, push, open PR (labels: conflicts, agent-resolved-needs-review), run claude-code-action" >&2
    fi
    echo "[dry-run] release notes: $web/releases/tag/$tag" >&2
    echo "[dry-run] patch-surface report vs $BASE_BRANCH (pre-merge):" >&2
    patch_surface "${prev:-$tag}" | sed 's/^/    /' >&2
    out synced false
    return 0
  fi

  git checkout -q -B "$branch" "$BASE_BRANCH"
  local conflicts=false
  if ! git merge --no-ff --no-edit -m "Merge upstream $tag" "refs/tags/$tag^{commit}"; then
    conflicts_list="$(git diff --name-only --diff-filter=U)"
    [[ -n "$conflicts_list" ]] || die "merge failed without conflicts"
    conflicts=true
    git add -A
    git commit --no-verify -q -m "Merge upstream $tag [unresolved conflicts]" \
      -m "Conflict markers are committed on purpose; an agent resolves them in follow-up commits."
  fi

  local body report
  body="$(mktemp)"
  report="$(patch_surface "$tag")"
  {
    echo "Automated sync of upstream release [\`$tag\`]($web/releases/tag/$tag)."
    echo
    echo "- Release notes: $web/releases/tag/$tag"
    [[ -n "$prev" ]] && echo "- Upstream diff since \`$prev\`: $web/compare/$prev...$tag"
    echo "- Triggered by workflow run: ${GITHUB_SERVER_URL:-https://github.com}/${GITHUB_REPOSITORY:-}/actions/runs/${GITHUB_RUN_ID:-}"
    echo
    if [[ "$conflicts" == true ]]; then
      echo "## Merge conflicts"
      echo
      echo "The merge had conflicts. Conflict markers are committed on this branch and an agent is resolving them."
      echo "**A human must review before merging.** Conflicted files:"
      echo
      sed 's/^/- `/; s/$/`/' <<<"$conflicts_list"
      echo
    else
      echo "Clean merge, no conflicts. CI runs on this PR; merge when green."
      echo
    fi
    echo "## Patch-surface report (vs \`$tag\`)"
    echo
    echo "$report"
  } >"$body"

  git push origin "$branch"
  ensure_labels
  local labels=(--label upstream-sync)
  [[ "$conflicts" == true ]] && labels+=(--label conflicts --label agent-resolved-needs-review)
  gh pr create --base "$BASE_BRANCH" --head "$branch" --title "Sync upstream $tag" \
    --body-file "$body" "${labels[@]}"
  rm -f "$body"
  local pr
  pr="$(gh pr view "$branch" --json number --jq .number)"
  out synced true
  out tag "$tag"
  out branch "$branch"
  out pr_number "$pr"
  out conflicts "$conflicts"
}

# ---------------------------------------------------------------------------------------------------------------
do_canary() {
  setup_git
  fetch_upstream
  local date branch up_sha status="clean" files="" web report="" repo_url
  date="$(date -u +%Y-%m-%d)"
  branch="canary/$date"
  up_sha="$(git rev-parse "$UPSTREAM_REMOTE/$UPSTREAM_BRANCH")"
  web="$(upstream_web_url)"
  repo_url="${GITHUB_SERVER_URL:-https://github.com}/${GITHUB_REPOSITORY:-OWNER/REPO}"
  log "canary: $UPSTREAM_REMOTE/$UPSTREAM_BRANCH @ ${up_sha:0:10} into $BASE_BRANCH"

  if git merge-base --is-ancestor "$up_sha" "$BASE_BRANCH"; then
    status="up-to-date"
  elif ! files="$(trial_merge_conflicts "$up_sha")"; then
    status="conflict"
  fi

  if [[ "$status" == clean ]]; then
    if ((DRY)); then
      echo "[dry-run] would: create $branch, merge --no-ff upstream master, push --force" >&2
    else
      git checkout -q -B "$branch" "$BASE_BRANCH"
      git merge --no-ff --no-edit -m "Canary merge of upstream $UPSTREAM_BRANCH ($date)" "$up_sha" >/dev/null
      report="$(patch_surface "$up_sha" || true)"
      git push --force origin "$branch"
    fi
  fi

  local body run_url ci_url
  run_url="$repo_url/actions/runs/${GITHUB_RUN_ID:-}"
  ci_url="$repo_url/actions?query=branch%3Acanary%2F$date"
  body="$(mktemp)"
  {
    echo "_Report only. This never opens a PR to \`$BASE_BRANCH\`. Last updated $(date -u '+%Y-%m-%d %H:%M UTC')._"
    echo
    echo "| | |"
    echo "|---|---|"
    echo "| Upstream | [\`$UPSTREAM_BRANCH @ ${up_sha:0:10}\`]($web/commit/$up_sha) |"
    echo "| Merge status | **$status** |"
    echo "| Canary branch | \`$branch\`$([[ $status == clean ]] && echo '' || echo ' (not pushed)') |"
    echo "| CI on canary branch | [$ci_url]($ci_url) |"
    echo "| This report's run | [$run_url]($run_url) |"
    echo
    if [[ "$status" == conflict ]]; then
      echo "### Conflicting files ($(wc -l <<<"$files" | tr -d ' '))"
      echo
      sed 's/^/- `/; s/$/`/' <<<"$files"
      echo
    fi
    [[ -n "$report" ]] && printf '### Patch surface\n\n%s\n' "$report"
  } >"$body"

  if ((DRY)); then
    echo "[dry-run] merge status: $status" >&2
    [[ -n "$files" ]] && { echo "[dry-run] conflicting files:" >&2; sed 's/^/    /' <<<"$files" >&2; }
    echo "[dry-run] would create/update issue '$CANARY_ISSUE_TITLE' with body:" >&2
    sed 's/^/    | /' "$body" >&2
    echo "[dry-run] would prune canary/* branches beyond the newest $CANARY_KEEP" >&2
    rm -f "$body"
    out canary_status "$status"
    return 0
  fi

  ensure_labels
  local num
  num="$(gh issue list --state open --label upstream-canary --search "\"$CANARY_ISSUE_TITLE\" in:title" \
    --json number,title --jq "[.[]|select(.title==\"$CANARY_ISSUE_TITLE\")][0].number // empty")"
  if [[ -n "$num" ]]; then
    gh issue edit "$num" --body-file "$body"
    log "updated issue #$num"
  else
    gh issue create --title "$CANARY_ISSUE_TITLE" --label upstream-canary --body-file "$body"
  fi
  rm -f "$body"

  # prune old canary branches (never touches main)
  git ls-remote --heads origin 'refs/heads/canary/*' | awk '{sub("refs/heads/","",$2); print $2}' | sort |
    head -n "-$CANARY_KEEP" | while read -r old; do
      [[ -n "$old" ]] && git push origin --delete "$old" || true
    done
  out canary_status "$status"
}

# ---------------------------------------------------------------------------------------------------------------
# Decides whether the CI-fix agent may run for a failed CI run on a sync/** branch.
do_fix_gate() {
  [[ -n "$BRANCH_ARG" ]] || die "--branch required"
  [[ "$BRANCH_ARG" == sync/* ]] || { log "not a sync/** branch"; out run false; return 0; }
  local pr head subj attempts next labels
  pr="$(gh pr list --head "$BRANCH_ARG" --state open --json number --jq '.[0].number // empty' 2>/dev/null || true)"
  if [[ -z "$pr" ]]; then log "no open PR for $BRANCH_ARG"; out run false; return 0; fi
  head="$(git rev-parse -q --verify "origin/$BRANCH_ARG" 2>/dev/null || git rev-parse HEAD)"
  if [[ -n "$SHA_ARG" && "$SHA_ARG" != "$head" ]]; then
    log "failed run is for $SHA_ARG but branch head is $head; stale, skipping"; out run false; return 0
  fi
  subj="$(git log -1 --format=%s "$head" 2>/dev/null || true)"
  if [[ "$subj" == *"[unresolved conflicts]"* ]]; then
    log "head is the unresolved-conflict commit; the conflict-resolution agent owns this, skipping"; out run false; return 0
  fi
  labels="$(gh pr view "$pr" --json labels --jq '.labels[].name' 2>/dev/null || true)"
  attempts="$(grep -c '^ci-fix-attempt-' <<<"$labels" || true)"
  if ((attempts >= MAX_FIX_ATTEMPTS)); then
    log "PR #$pr already had $attempts CI-fix attempts; giving up"
    if ! grep -qx 'needs-human' <<<"$labels"; then
      ensure_labels
      act gh pr edit "$pr" --add-label needs-human
      act gh pr comment "$pr" --body "CI is still failing after $MAX_FIX_ATTEMPTS automated fix attempts. Needs a human."
    fi
    out run false
    return 0
  fi
  next=$((attempts + 1))
  ensure_labels
  act gh pr edit "$pr" --add-label "ci-fix-attempt-$next"
  log "CI-fix attempt $next/$MAX_FIX_ATTEMPTS for PR #$pr"
  out run true
  out attempt "$next"
  out pr_number "$pr"
}

case "$MODE" in
  sync) do_sync ;;
  canary) do_canary ;;
  fix-gate) do_fix_gate ;;
esac
