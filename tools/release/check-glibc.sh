#!/usr/bin/env bash
# Usage: check-glibc.sh <binary> [max-version]
# Fails when the ELF binary needs a GLIBC symbol version above max-version (default 2.35, Ubuntu 22.04 / Debian 12).
set -euo pipefail

bin="${1:?usage: check-glibc.sh <binary> [max-version]}"
max="${2:-2.35}"
[ -f "$bin" ] || { echo "binary not found: $bin" >&2; exit 2; }

need="$(objdump -T "$bin" | { grep -oE 'GLIBC_[0-9]+(\.[0-9]+)+' || true; } | sed 's/^GLIBC_//' | sort -uV | tail -n 1)"
[ -n "$need" ] || { echo "FAIL: no GLIBC symbol versions found in $bin" >&2; exit 1; }
echo "$bin requires glibc $need (max allowed $max)"

if [ "$(printf '%s\n%s\n' "$need" "$max" | sort -V | tail -n 1)" != "$max" ]; then
  echo "::error::$bin requires glibc $need, above the supported floor $max"
  exit 1
fi
