#requires -Version 7
<#
Signing hook for .github/workflows/release.yml (job sign-hook, Windows runner). It runs only when the repository
variable PATCHSYNC_SIGN_HOOK is 'true'. Usage: sign-artifacts.ps1 [-ArtifactsDir <dir>]   (default: artifacts)

This shipped version is a STUB: it prints what the owner must implement and exits 1, so enabling the hook
without implementing signing fails the release before any draft is created. It references no secret; put
signing credentials in GitHub secrets or an environment you create, and reference them only in your version.
#>
param([string]$ArtifactsDir = 'artifacts')

[Console]::Error.WriteLine(@"
sign-artifacts.ps1: signing is not implemented (stub). PATCHSYNC_SIGN_HOOK=true needs an owner implementation.
Artifacts directory: $ArtifactsDir (one cli-<rid> folder per RID, each holding patchsync-<version>-<rid>.zip
and its -symbols archive).

To implement, replace this stub so that it, for win-x64 and win-arm64:
  1. extracts patchsync-<version>-<rid>.zip and Authenticode-signs patchsync.exe, either
       signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /f <cert.pfx> /p <password> patchsync.exe
     or with Azure Trusted Signing (azure/trusted-signing-action, or signtool with the Trusted Signing dlib);
  2. checks it: signtool verify /pa patchsync.exe
  3. drops the "unsigned build" line from README.txt and re-creates the zip under the same name;
  4. exits 0 only when every archive was signed.
This script alone is not enough: a script cannot upload workflow artifacts. Also edit the sign-hook job in
.github/workflows/release.yml: after its Sign step, add an actions/upload-artifact@v4 step per signed cli-<rid>
folder (same artifact name cli-<rid>, overwrite: true), so the release job's SHA256SUMS.txt and draft release
pick up the signed archives. Without that step the release publishes the unsigned ones.
macOS (codesign + notarytool) and the optional Linux GPG signature: see tools/release/sign-artifacts.sh.
"@)
exit 1
