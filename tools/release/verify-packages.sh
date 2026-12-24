#!/usr/bin/env bash
# Verifies the NuGet packages in a directory: README, license, repository commit, lib/net11.0 dll,
# no pdb in lib/, no CLI/Tests dependency, and a matching .snupkg. Usage: verify-packages.sh <dir>
set -euo pipefail
dir="${1:?usage: verify-packages.sh <dir>}"
fail=0
err() { echo "FAIL: $*" >&2; fail=1; }

# unzip when present, else python's zipfile (Git Bash on Windows often has no unzip).
if command -v unzip >/dev/null 2>&1; then
  zlist() { unzip -Z1 "$1"; }
  zcat_() { unzip -p "$1" "$2"; }
else
  PY=$(command -v python3 || command -v python)
  zlist() { "$PY" -I -c 'import sys,zipfile; print("\n".join(zipfile.ZipFile(sys.argv[1]).namelist()))' "$1"; }
  zcat_() { "$PY" -I -c 'import sys,zipfile; sys.stdout.buffer.write(zipfile.ZipFile(sys.argv[1]).read(sys.argv[2]))' "$1" "$2"; }
fi

shopt -s nullglob
pkgs=("$dir"/*.nupkg)
[ "${#pkgs[@]}" -gt 0 ] || { echo "FAIL: no .nupkg in $dir" >&2; exit 1; }

for pkg in "${pkgs[@]}"; do
  [[ "$pkg" == *.snupkg ]] && continue
  name=$(basename "$pkg")
  files=$(zlist "$pkg" | tr -d '\r')
  nuspec_name=$(grep -m1 '\.nuspec$' <<<"$files" || true)
  [ -n "$nuspec_name" ] || { err "$name: no .nuspec"; continue; }
  nuspec=$(zcat_ "$pkg" "$nuspec_name" | tr -d '\r')

  grep -qx 'README.md' <<<"$files" || err "$name: README.md missing at package root"
  grep -q '<readme>README.md</readme>' <<<"$nuspec" || err "$name: nuspec has no <readme>"
  grep -Eq '<license type="expression">[^<]+</license>' <<<"$nuspec" || err "$name: no license expression"
  grep -Eq '<repository [^>]*commit="[0-9a-f]{7,}"' <<<"$nuspec" || err "$name: <repository> has no commit"
  grep -Eq '^lib/net11\.0/.+\.dll$' <<<"$files" || err "$name: no lib/net11.0/*.dll"
  if grep -Eq '^lib/.*\.pdb$' <<<"$files"; then err "$name: pdb found under lib/"; fi
  if grep -Eq 'id="ChunkFerry\.(CLI|Tests|CLI\.Tests)"' <<<"$nuspec"; then err "$name: depends on CLI/Tests"; fi

  version=$(sed -n 's|.*<version>\([^<]*\)</version>.*|\1|p' <<<"$nuspec" | head -1)
  case "$name" in
    ChunkFerry.Formats.*) need=ChunkFerry.SDK ;;
    ChunkFerry.SDK.*) need=ChunkFerry.Common ;;
    *) need= ;;
  esac
  if [ -n "$need" ]; then
    grep -Eq "<dependency id=\"$need\" version=\"$version\"" <<<"$nuspec" || err "$name: no $need dependency at version $version"
  fi

  snupkg="${pkg%.nupkg}.snupkg"
  [ -f "$snupkg" ] || err "$name: matching .snupkg missing"
  echo "checked $name"
done

if [ "$fail" -eq 0 ]; then echo "All packages verified."; fi
exit "$fail"
