#!/usr/bin/env bash
# Usage: check-aot-warnings.sh <publish.log>
# Fails on any NativeAOT/trim warning in the publish log, and on any suppression in the sources.
set -euo pipefail

log="${1:?usage: check-aot-warnings.sh <publish.log>}"
[ -f "$log" ] || { echo "log not found: $log" >&2; exit 2; }
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
fail=0

if grep -E '(warning|error) (IL|ILC)[0-9]+' "$log"; then
  echo "FAIL: AOT/trim warnings in $log" >&2
  fail=1
fi

shopt -s nullglob
dirs=("$root/ChunkFerry.CLI" "$root/ChunkFerry.SDK" "$root/ChunkFerry.Common" "$root"/ChunkFerry.Formats.*)
if grep -rnE --include='*.cs' 'UnconditionalSuppressMessage|#pragma warning disable[[:space:]]+(.*[[:space:],])?IL[0-9]' \
     --exclude-dir=obj --exclude-dir=bin "${dirs[@]}"; then
  echo "FAIL: AOT/trim suppressions in sources" >&2
  fail=1
fi

[ "$fail" -eq 0 ] && echo "OK: no AOT/trim warnings or suppressions"
exit "$fail"
