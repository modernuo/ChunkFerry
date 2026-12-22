#!/usr/bin/env bash
# Release notes for .github/workflows/release.yml. Usage: changelog-notes.sh <tag> [changelog]   (default: CHANGELOG.md)
# Prints the body of the CHANGELOG section '## [X.Y.Z]' for tag vX.Y.Z or vX.Y.Z-<suffix> (a pre-release uses the notes
# of the version it precedes), without the heading and without leading or trailing blank lines. Prints nothing when
# there is no such section and exits 0, so the workflow can fall back to generated notes.
set -euo pipefail
tag="${1:?usage: changelog-notes.sh <tag> [changelog]}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
changelog="${2:-$root/CHANGELOG.md}"
ver="${tag#v}"
ver="${ver%%-*}"
[ -f "$changelog" ] || exit 0
# The section ends at the next '## ' heading or at the link references ('[x]: url') closing the file.
awk -v heading="## [$ver]" '
  { sub(/\r$/, "") }
  /^## / { if (found) exit; found = (index($0, heading) == 1); next }
  found && /^\[[^]]+\]: / { exit }
  found { lines[++n] = $0; if ($0 != "") { if (!first) first = n; last = n } }
  END { if (first) for (i = first; i <= last; i++) print lines[i] }
' "$changelog"
