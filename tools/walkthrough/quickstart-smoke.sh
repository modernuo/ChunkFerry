#!/usr/bin/env bash
# Quickstart smoke test: init --quickstart to a dir: target, patch an empty install with --trusted-key, verify.
# Usage: quickstart-smoke.sh [path-to-chunkferry]   (or CHUNKFERRY_CLI; default: dotnet run --project ChunkFerry.CLI --)
# The published binary is chunkferry(.exe): dotnet publish ChunkFerry.CLI -c Release -> ChunkFerry.CLI/bin/Release/net11.0/<rid>/publish/.
# Exits non-zero on any failure. Generated keys live only in a temp dir that is removed on exit.
#
# JSON parsing prefers jq, then python3, then a sed/grep fallback. The fallback assumes the compact single-line
# envelope the CLI writes ({"command":...,"ok":true,...}): it checks the envelope's leading top-level "ok" and reads
# only simple (unescaped) string fields such as channelUrl and keyPath; it does not handle nested or escaped values.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite dir:/file:// arguments as paths

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cli_arg="${1:-${CHUNKFERRY_CLI:-}}"
if [ -n "$cli_arg" ]; then cli=("$cli_arg"); else cli=(dotnet run --project "$repo/ChunkFerry.CLI" --); fi

tmp="$(mktemp -d)"
command -v cygpath >/dev/null 2>&1 && tmp="$(cygpath -m "$tmp")"   # Git Bash: native exe needs a Windows path
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/source/data"
head -c 200000 /dev/urandom > "$tmp/source/a.bin"
head -c 80000 /dev/urandom > "$tmp/source/data/b.bin"
echo hello > "$tmp/source/readme.txt"

if command -v jq >/dev/null 2>&1; then parser=jq
elif python3 -c 'import json' >/dev/null 2>&1; then parser=python3
else parser=sed; fi

# json_ok: top-level ok is true. json_field NAME: the string field data.NAME.
json_ok() {
  case "$parser" in
    jq) [ "$(jq -r '.ok' <<<"$out" 2>/dev/null)" = true ] ;;
    python3) python3 -c 'import json,sys; sys.exit(0 if json.load(sys.stdin).get("ok") is True else 1)' <<<"$out" 2>/dev/null ;;
    *) grep -Eq '^\{"command":"[^"]*","ok":true' <<<"$out" ;;
  esac
}
json_field() {
  case "$parser" in
    jq) jq -r ".data.$1 // empty" <<<"$out" ;;
    python3) python3 -c 'import json,sys; print(json.load(sys.stdin)["data"].get(sys.argv[1]) or "")' "$1" <<<"$out" ;;
    *) sed -n "s/.*\"$1\":\"\([^\"]*\)\".*/\1/p" <<<"$out" | head -1 | sed 's/\\/\//g' ;;
  esac
}

# Runs the CLI with --json; stdout must be one JSON document with top-level ok=true. Sets $out.
step() {
  local name="$1"; shift
  local rc=0
  out="$("${cli[@]}" "$@" --json)" || rc=$?
  if [ "$rc" -ne 0 ] || ! json_ok; then
    echo "FAIL: $name (exit $rc)" >&2; echo "$out" >&2; exit 1
  fi
  echo "ok: $name"
}

step quickstart init "$tmp/workspace" --quickstart --source "$tmp/source" --target "dir:$tmp/cdn"
channel_url="$(json_field channelUrl)"
key_path="$(json_field keyPath)"
[ -n "$channel_url" ] && [ -f "$key_path.pub.pem" ] || { echo "FAIL: no channelUrl or public key in quickstart result" >&2; exit 1; }

player=(--url "$channel_url" --install "$tmp/install" --trusted-key "$key_path.pub.pem" --channel-id prod)
step patch patch "${player[@]}"
step verify verify "${player[@]}"

# Back up the key, restore it elsewhere, and check that players accept what the restored key signs.
export CHUNKFERRY_KEY_PASSWORD="smoke test password"
step "key export" key export --workspace "$tmp/workspace" --out "$tmp/backup/smoke.keybackup"
step "key import" key import "$tmp/backup/smoke.keybackup" --out "$tmp/restored/smoke.key"
step "sign with the restored key" sign "$tmp/cdn/prod" --key "$tmp/restored/smoke.key"
step "verify the restored key's signature" verify "${player[@]}"

[ "$(find "$tmp/install" -type f -not -path '*/.chunkferry*' | wc -l)" -eq 3 ] || { echo "FAIL: install does not hold 3 files" >&2; exit 1; }
echo "quickstart smoke passed"
