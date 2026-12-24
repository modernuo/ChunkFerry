#!/usr/bin/env bash
# Signing hook for .github/workflows/release.yml (job sign-hook, macOS runner). It runs only when the repository
# variable CHUNKFERRY_SIGN_HOOK is 'true'. Usage: sign-artifacts.sh [artifacts-dir]   (default: artifacts)
#
# This version is a stub: it prints what the owner must implement and exits 1, so enabling the hook
# without implementing signing fails the release before any draft is created. It references no secret; put
# signing credentials in GitHub secrets or an environment you create, and reference them only in your version.
set -euo pipefail
dir="${1:-artifacts}"

cat >&2 <<MSG
sign-artifacts.sh: signing is not implemented (stub). CHUNKFERRY_SIGN_HOOK=true needs an owner implementation.
Artifacts directory: $dir (one cli-<rid>/ folder per RID, each holding chunkferry-<version>-<rid>.{zip,tar.gz}
and its -symbols archive).

To implement, replace this stub so that it, for each archive:
  osx-arm64 (this script, macOS runner):
    1. extract the archive; sign the binary with hardened runtime and a timestamp:
         codesign --force --options runtime --timestamp --sign "Developer ID Application: <name> (<team>)" chunkferry
    2. notarize (a bare binary cannot be stapled; Gatekeeper checks the ticket online):
         ditto -c -k chunkferry chunkferry.zip
         xcrun notarytool submit chunkferry.zip --apple-id <id> --team-id <team> --password <app-specific> --wait
  linux-x64 / linux-arm64 (optional):
    gpg --batch --armor --detach-sign chunkferry-<version>-<rid>.tar.gz   (ship the .asc next to the archive)
  win-x64 / win-arm64: see tools/release/sign-artifacts.ps1 (signtool or Azure Trusted Signing).
Then:
  - drop the "unsigned build" line from the archive README.txt and re-create the archive under the same name;
  - exit 0 only when every archive was signed.
This script alone is not enough: a script cannot upload workflow artifacts. Also edit the sign-hook job in
.github/workflows/release.yml: after its Sign step, add an actions/upload-artifact@v4 step per signed cli-<rid>
folder (same artifact name cli-<rid>, overwrite: true), so the release job's SHA256SUMS.txt and draft release
pick up the signed archives. Without that step the release publishes the unsigned ones.
Manifest signing (ECDSA P-256, chunkferry sign) is a separate concern: see docs/signing-and-keys.md.
MSG
exit 1
