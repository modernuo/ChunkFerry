#!/usr/bin/env bash
# Guards a release tag against the repo version. Usage: check-version.sh <tag>   (e.g. v1.0.0 or v1.0.0-rc.1)
# Passes when the tag is X.Y.Z or X.Y.Z-<suffix> with X.Y.Z equal to VersionPrefix. Prints the VersionSuffix
# to build with (empty for a stable release); exits 1 with a message otherwise.
set -euo pipefail
tag="${1:?usage: check-version.sh <tag>}"
ver="${tag#v}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
prefix="$(dotnet msbuild "$root/Directory.Build.props" -getProperty:VersionPrefix | tr -d '\r\n ')"
if [[ ! "$ver" =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-([0-9A-Za-z.-]+))?$ ]]; then
  echo "check-version: tag '$tag' is not X.Y.Z or X.Y.Z-<suffix>" >&2
  exit 1
fi
if [[ "${BASH_REMATCH[1]}" != "$prefix" ]]; then
  echo "check-version: tag '$tag' does not match VersionPrefix $prefix in Directory.Build.props" >&2
  exit 1
fi
echo "${BASH_REMATCH[3]}"
