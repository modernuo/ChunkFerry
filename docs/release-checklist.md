# Release checklist (1.0.0)

Every release criterion in [the design doc](../dev-docs/design.md#release-criteria) mapped to the
evidence that proves it. An **automated** row names the tests that prove it; they run in `dotnet test` and in CI on
Windows and Linux (macOS runners are unavailable; see row 7). A **manual** row is an owner step that cannot be proven from the repository. Its box stays
unchecked until the owner records the result in that row.

Status: `[x]` = evidence exists and passes; `[ ]` = open.

## Release criteria

| # | Criterion | Evidence type | Evidence | Status |
|---|---|---|---|---|
| 1 | Resumable: killing `patch` at any point and re-running completes without re-downloading verified bytes, and no file is left in a mixed state | automated | `CrashMatrixTests` (a crash injected at every fault point, and a real child process killed during the download, each followed by a re-run), `PatchEngineV2Tests`, `JournalReplayerTests`, `StagingAreaTests` | [x] |
| 2 | Tamper-evident: a manifest whose signature does not verify is rejected before any file is touched; a chunk or file whose hash mismatches is never committed | automated | `ClientSignatureTests.VerificationRunsBeforeDeserialize`, `ClientSignatureTests.Rejection_TouchesNoDisk_Sentinel`, `ManifestSignatureTests`, `TamperTests` | [x] |
| 3 | Contained: no manifest content causes a read, write or delete outside the install root or the managed set | automated | `ManifestPathTests` (path safety), `ContainmentTests`, `InstallPathGuardTests`, `ManagedScopeTests`, `ReleaseBuilderManagedTests`. The symlink cases skip where links cannot be created (Windows without the privilege) and run on Linux CI. | [x] |
| 4 | Repair: `repair` restores every managed file and leaves unmanaged files byte-identical | automated | `RepairTests`, `RepairCommandTests`, `PlayerToolsServiceTests.Repair_RestoresDeletedFile_LeavesUnmanagedFileByteIdentical` | [x] |
| 5 | Formats: delta patching for UOP containers and ModernUO packs, on synthetic data | automated | `UopDeltaEndToEndTests`, `UoPackDeltaEndToEndTests`, `FormatDeltaEndToEndTests`, `UnitTilerTests`, `BenchmarkMethodologyTests` | [x] |
| 5 | Formats on real data (manual): shipped benchmark report | manual | [`dev-docs/benchmarks.md`](../dev-docs/benchmarks.md), run with `CHUNKFERRY_BENCH=1`. Rule: plugin wire bytes ≤ plain wire bytes on every upgrade. Data: uo-packs classic-1.6 → classic-1.7 → classic-1.7.1 (current zstd packs), and three `.uop` files from one real client with synthetic entry edits. **Open:** re-run the benchmark on these packs (the committed report predates them); no real UOP old/new client pair (`CHUNKFERRY_UO_CLIENT_OLD`). | [ ] |
| 6 | Hosting: end-to-end patch against an in-process HTTP server emulating a single-range and a multi-range host | automated | `FreshInstallEndToEndTests` (single-range, multi-range, coalescing, ignored ranges, and real loopback sockets), `DeltaEndToEndTests` (single-range and multi-range), `HttpRangesTests`, `MultipartByteRangesReaderTests` | [x] |
| 6 | Hosting on real CDNs (manual): Cloudflare R2 (single-range) and one multi-range host | manual | No run recorded. The three hosting guides mark range behaviour "unverified (owner to measure)". The owner publishes to R2 and patches an empty folder (the "check" step of [the R2 guide](hosting-cloudflare-r2.md)), then repeats with `--multi-range` on a host that answers `multipart/byteranges`, and records here the host, date, command and result. | [ ] |
| 7 | Cross-platform: guards on the release workflow, package metadata and version | automated | `ReleaseWorkflowTests`, `PackageMetadataTests`, `VersionTests` (text and script checks only: they do not run GitHub Actions) | [x] |
| 7 | Cross-platform (manual): `dotnet test` and `tools/walkthrough/quickstart-smoke.sh` pass on a Mac | manual | Not done. Run by hand, since GitHub's macOS runners are unavailable; record date, macOS version and result here. | [ ] |
| 7 | Cross-platform (manual): CI green on Windows and Linux | manual | Push the branch and record the green `ci.yml` run URL here. Tests that only run on Linux or macOS: POSIX `0600`/`0700` credential modes (`CredentialStoreTests`), case-sensitive renames (`LayoutChangeTests`), file symlinks, and a source file shrinking under a plugin (`ReleaseBuilderTests`). CI must also restore the `Microsoft.CodeAnalysis.CSharp` 5.0.0 test dependency (Roslyn; so far restored only from a local package cache). | [ ] |
| 7 | Cross-platform (manual): AOT CLI binaries for the four RIDs | manual | `gh workflow run release.yml -f dry_run=true --ref <branch>`, then record the run URL with four green CLI jobs here. Unproven until then: the `windows-11-arm` and `ubuntu-22.04-arm` runner toolchains, the Linux glibc 2.35 check (`tools/release/check-glibc.sh`), and the Linux native symbol names collected into the `-symbols` archives. | [ ] |
| 8 | Owner tool: empty folder to a published, signed channel through the CLI (automated half) | automated | `EndToEndCliTests.Quickstart_Then_Patch_Then_Verify_ThroughCliBuilder`, `QuickstartServiceTests`, `LauncherSnippetCompileTests`; CI also runs `tools/walkthrough/quickstart-smoke.sh` and `tools/walkthrough/quickstart-smoke.ps1` on Windows and Linux | [x] |
| 8 | Owner tool walkthrough (manual): a person new to the repo follows [the quickstart](shard-owner-quickstart.md) with only the CLI/TUI | manual | Not done. Record who, date, host OS, CDN and duration here, and file every place they got stuck. | [ ] |

## Owner-only release steps

These need the owner's accounts or credentials and are never run by automation:

- [ ] Run the manual rows above and record their results.
- [ ] Code signing: implement `tools/release/sign-artifacts.ps1` (Windows: signtool or Azure Trusted Signing) and
      `tools/release/sign-artifacts.sh` (macOS: codesign and notarization; Linux: optional detached GPG signatures).
      Both shipped scripts are stubs that print instructions and exit 1. The scripts are not enough on their own:
      also edit the `sign-hook` job of `.github/workflows/release.yml` to re-upload the signed archives after its
      Sign step (`actions/upload-artifact`, same `cli-<rid>` name, `overwrite: true`), or the release publishes the
      unsigned ones. Then set the repository variable `CHUNKFERRY_SIGN_HOOK` to `true`. Without it, the four CLI archives are published unsigned and their README says so.
- [ ] Set the 1.0.0 date in [`CHANGELOG.md`](../CHANGELOG.md) to the tag date.
- [ ] Push the branch, merge, and push the tag `v1.0.0`. `release.yml` builds everything and creates a **draft**
      GitHub release whose notes are the CHANGELOG's 1.0.0 section.
- [ ] Review the draft (four CLI archives plus `-symbols` archives, four `.nupkg` and `.snupkg`, `SHA256SUMS.txt`)
      and undraft it.
- [ ] Push the four packages (`ChunkFerry.Common`, `ChunkFerry.SDK`, `ChunkFerry.Formats.Uop`,
      `ChunkFerry.Formats.UoPack`) to nuget.org from the draft's `.nupkg` files. The workflow never pushes them.
- [ ] In `site/.vitepress/theme/Landing.vue`, replace the "in final testing" notice with a download link.
- [ ] After the tag, freeze the 1.0 API on `main`: in each of the four projects move every line of
      `PublicAPI.Unshipped.txt` (except `#nullable enable`) to `PublicAPI.Shipped.txt`, and set
      `<PackageValidationBaselineVersion>1.0.0</PackageValidationBaselineVersion>` next to `EnablePackageValidation`
      in `Directory.Build.props`, so later builds fail on a breaking change to the 1.0 surface.

## Owner sign-off

Decisions taken during implementation. Checked ones were approved by the owner on 2026-12-23.

- [x] **Signature algorithm: ECDSA P-256 vs Ed25519.** 1.0 signs with ECDSA P-256 / SHA-256, built into .NET
      on every OS and AOT-safe. .NET 11 has no built-in Ed25519, so switching needs a third-party library. The
      signature envelope carries an algorithm id, so another algorithm can be added later without a format break.
- [x] **F7: private key storage.** `keygen` DPAPI-protects the private key on Windows by default (`--plaintext` for
      a portable PEM), writes a `0600` PEM on Linux and macOS, and accepts PEM text in `CHUNKFERRY_SIGNING_KEY` for CI.
      `key export` and `key import` move it between PCs as a password-protected file.
- [x] **F17: `channel.json` rollback by replay (mitigated).** `channel.json` carries a `sequence` raised on every
      write, and each install refuses a lower sequence of the channel it was last updated from
      (`StaleChannelException`, CLI `channel.replayed`). It also names its channel (refused against
      `ExpectedChannelId` / `--channel-id`) and its manifest's SHA-256. Remaining limit: a fresh install, with no
      recorded sequence, can still be served an older signed `channel.json` (see the
      [threat model](signing-and-keys.md#threat-model)). The owner accepted this residual risk.
- [x] **Spec amendments** (in the maintainers' internal spec): D7 (what the client may delete:
      tombstones in scope, carried forward, and files blocking a new managed path, each only while it is what
      the client installed), D13 (the `files` and `versions`
      subcommands, `init --quickstart` and `--clear-credentials`) and D8 (the
      `IFormatPlugin` contract, stored-bytes unit identity, format chunks up to 4 MiB, frozen tiling).
- [x] **Short-piece cap factor 4.** A file with more than `4 × (length / MinSize) + 1` short pieces is chunked as a
      plain file. A factor of 1 would reject the real `tileart.uop` (446 short pieces against a strict cap of 348).
      The cap is part of the frozen `uop-v1`/`uopack-v1` tiling.
- [x] **`RequireSignature` default.** Default `true` (secure by default; a client without trusted keys
      throws, and unsigned development use sets `RequireSignature = false`).

## Known limitations

Known behaviour of 1.0, recorded so it is not mistaken for a release blocker. The player-facing ones are also in
[troubleshooting](troubleshooting.md#known-limitations).

- **No warning when a recognised file is cut opaque.** A `.uop` or pack file that a plugin recognises but whose
  structure it cannot use (for example a damaged `.uop`) keeps its format id and is chunked like a plain file,
  without a warning. A `build.formatOpaque` warning is planned after 1.0. Data errors that make the plugin fail
  outright still warn with `build.formatFallback`.
- **The TUI publish has no extra confirmation.** Submitting the TUI's Publish form publishes at once. The planned
  one-line "Publish <version> to <channel>?" prompt is not part of 1.0.
- **Duplicate capped-read code.** The CLI keeps its own copy of the SDK's bounded storage read
  (`WorkspaceService.ReadCappedAsync` beside the SDK's internal `CappedRead`). Same limits; a cleanup for later.
- **`channel.json` replay to a fresh install (F17)**, above: replay is refused per install, so only an install with
  no recorded sequence can be served an older signed channel.
- **Expected channel id is opt-in.** A launcher that does not set `ExpectedChannelId` accepts a `channel.json` signed
  with the same key for another channel (`prod` served at the `beta` URL).
- **A promote that dies mid-swap is not recovered automatically.** `promote --force` moves the target version's
  files aside to `versions/.promote-backup-<id>/` while it swaps in the promoted copy; after a crash in between, the
  backup stays and nothing restores it. Recovery is manual: [troubleshooting](troubleshooting.md#promote-interrupted).
- **Tombstones never expire.** Delete entries are carried into every later release of a channel, so the list only
  grows.
- **Files in use are detected on Windows only.** `InstallFilesInUseException` relies on Windows sharing modes. On
  Linux and macOS an open file does not block the check, so the commit proceeds while the game runs.
- **The sample's exit code on a `403` for `channel.json`.** `samples/MinimalLauncher` exits 5 (network), while the
  CLI reports exit 1 ("no channel.json"): the sample cannot tell which file the 403 was for.
- **The pack converter rules (D9) belong to ClassicUO.** Stable atlas pages, isolated frames and deterministic
  output are the converter's job, tracked in the ClassicUO repository. ChunkFerry only measures them (the D9
  diagnostics in the benchmark report).
