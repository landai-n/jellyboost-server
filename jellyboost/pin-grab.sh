#!/usr/bin/env bash
# Pin jellyboost-grab: write jellyboost/grab.ref and copy its contract examples into jellyboost/grab-contract,
# both at the given tag, so the build tests GrabClient against them without access to the grab repository.
# Usage: jellyboost/pin-grab.sh v1.0.0 [path to a jellyboost-grab checkout, default ../../jellyboost-grab]
set -euo pipefail

tag="${1:?usage: $0 <tag> [grab checkout]}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
grab="${2:-$here/../../../jellyboost-grab}"

git -C "$grab" fetch -q --tags
commit="$(git -C "$grab" rev-parse "$tag^{commit}")"
version="$(git -C "$grab" show "$commit:service/jellyboost_grab/__init__.py" | sed -n 's/^__version__ = "\(.*\)"/\1/p')"
[[ "v$version" == "$tag" ]] || { echo "tag $tag does not match __version__ $version" >&2; exit 1; }

rm -rf "$here/grab-contract"
mkdir -p "$here/grab-contract"
git -C "$grab" archive "$commit" contract | tar -x -C "$here/grab-contract" --strip-components=1
printf 'version=%s\ncommit=%s\n' "$version" "$commit" > "$here/grab.ref"
echo "pinned jellyboost-grab $version ($commit): $(ls "$here/grab-contract" | wc -l | tr -d ' ') contract examples"
