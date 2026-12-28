# Changelog

All notable changes to ChunkFerry are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and ChunkFerry uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The NuGet packages and the `chunkferry` CLI share one
version number.

SemVer covers the public API of the four NuGet packages: the public types and members in the `ChunkFerry.Common.*`,
`ChunkFerry.SDK.*`, `ChunkFerry.Formats.Uop` and `ChunkFerry.Formats.UoPack` namespaces, as recorded in each package's
`PublicAPI.Shipped.txt`. Some `ChunkFerry.Common` types (the chunk codec, the bundle and chunk-table formats) are
public only because the SDK package builds on them; they are covered too, but a launcher does not need them. Internal
types are not covered, and the `chunkferry` CLI's assemblies are an application, not a library API.

## [Unreleased]

### Fixed

- Patch and repair throw `PatchIncompleteException` (CLI `install.incomplete`) when a staged replacement
  is lost during commit. A locked obsolete file no longer drops out of the install record before it can be checked.
- Updates reuse local chunks after a boundary-only change and handle managed directory-to-file transitions
  across skipped releases. Scan and repair include obsolete spellings removed after a rename.
- Promotion preserves published version names even after local cleanup. Cleanup keeps legacy release folders
  needed for republishing. Publish retries explain how to keep the original target and signing options.
- Quickstart remembers the source when given workspace settings. Builds record the actual CLI version.
- The CLI's legacy workspace reader works with strict NativeAOT publishing.

## [1.0.0] - Unreleased

The first release. ChunkFerry ships game client updates from any static CDN or bucket: players download only
the parts of files that changed, every release is signed with the owner's key, and an interrupted update
resumes safely. It works with any game's files, and has extra support for Ultima Online: vanilla UO clients (UOP/MUL
files) and ModernUO client packs. Start with the [quickstart](docs/quickstart.md) or the
[SDK integration guide](docs/sdk-integration.md). Known limitations of 1.0 are listed in
[troubleshooting](docs/troubleshooting.md#known-limitations).

### Added

#### Hosting format

- A published release is plain static files, so any CDN or bucket that serves HTTP range requests can host it:
  `channel.json` points at the current version, and `versions/<version>/` holds `manifest.json.zst` (schema 1), its
  signature `manifest.json.zst.sig`, the chunk table `chunks.bin.zst` and the chunk bundles `bundles/*.cfb`. No server-side
  code. The manifest and the chunk table are zstd-compressed; hashes and signatures cover the
  compressed files.
- Programs (ELF, Mach-O and `#!/` scripts) are flagged in the manifest when a version is built, on any OS, and Linux and
  macOS clients make them executable.
- Clients can read chunk bundles of earlier versions of the same channel, for a later tool that shares them. This
  version's `build` always makes self-contained versions.
- Files are split with content-defined chunking (`fastcdc-v1`: 16 KiB minimum, 64 KiB average, 256 KiB maximum
  chunks). Each chunk is stored once per version as its own zstd frame, deduplicated across files, in bundles of
  about 64 MiB.
- Update packs: `publish` makes patches from the last three published versions (`defaults.updatePacks`), so a player on
  one of them downloads only what changed inside each chunk, plus a small difference instead of the full file and chunk
  lists. When no pack fits, the client downloads whole chunks. Measurements on several games are in
  [`docs/game-updates.md`](docs/game-updates.md).
- Content boundaries: tell `build` where the pieces of a file start (a `.boundaries` file beside it,
  `defaults.boundaries`, or `ReleaseBuildOptions.Boundaries`), so moved pieces cost nothing.
- The client reuses matching chunks from every managed file already on the player's disk, not only from the file
  at the same path, and keeps a hash cache in `.chunkferry/` so later updates do not re-read unchanged files.
- Downloads use HTTP range requests and merge neighbouring ranges. By default each request asks for one range,
  which works on every CDN with range support. Hosts that answer several ranges in one request
  (`multipart/byteranges`) can be enabled per host; if such a host answers wrongly, the client falls back to one
  range per request with warning `multirange-unsupported`. Every range answer must be `206 Partial Content` with a
  matching `Content-Range`; anything else is refused.
- Request sizes follow the size of the download (4 to 32 MiB), so all parallel connections stay busy until the end.
- Hosting guides for [Cloudflare R2](docs/hosting-cloudflare-r2.md),
  [AWS S3 + CloudFront](docs/hosting-aws-s3-cloudfront.md) and [Bunny](docs/hosting-bunny.md).

#### Signing

- `manifest.json.zst` and `channel.json` are signed with ECDSA P-256 / SHA-256. The `.sig` file can hold several
  signatures, so a release can be signed with an old and a new key during key rotation.
- The client checks the signature against the trusted public keys before it parses the file or touches the
  install. A manifest that fails is rejected before any file is written; a downloaded chunk or file whose SHA-256
  does not match is never installed.
- `channel.json` names its channel, a `sequence` raised by every publish, and the SHA-256 of the
  current `manifest.json.zst`. A client refuses another channel's file (when it sets `ExpectedChannelId`), a manifest
  other than the one named, and, per install, an older `channel.json` than the newest one it was updated from, so a
  replayed signed file cannot downgrade an installed client, also after switching to another channel and back.
- Installs only go forward: an install that was updated from a channel refuses a release picked by version number
  (`InstallFollowsChannelException`, CLI `channel.versionRefused`), unless it is the installed one. A launcher can also set
  `PatchClientOptions.MinimumChannelSequence`, so a new install refuses an old signed `channel.json`
  (`ChannelBelowMinimumException`).
- Private keys from `chunkferry keygen` are DPAPI-protected on Windows by default, and `0600` PEM files on Linux and
  macOS. `--plaintext` writes a portable PEM, and CI can pass the key in `CHUNKFERRY_SIGNING_KEY`.
  `chunkferry key export` writes a password-protected backup that `key import` restores on any PC, also
  when its keyboard enters accented letters in the password differently. See
  [signing and keys](docs/signing-and-keys.md).

#### SDK (`ChunkFerry.SDK`)

- `ChunkFerryClient`, the client a launcher uses:
  - `GetChannelAsync` reads the signed `channel.json` and returns a `ChannelInfo` (channel id, sequence, current
    version and its manifest SHA-256).
  - `GetCurrentReleaseAsync` loads and verifies the channel's current release in one call (`GetChannelReleaseAsync`
    does the second half for a `ChannelInfo` already read; one that was not verified with this client's trusted keys, or
    that is for another channel than `ExpectedChannelId`, is refused). `GetReleaseAsync` loads a given version, and
    `GetVerifiedChannelBytesAsync` returns the verified bytes of `channel.json`.
  - `GetUpdateAsync(installDir)` loads the current release for an install and uses an update pack when one fits
    (`GetChannelUpdateAsync(channel, installDir)` does it for a `ChannelInfo` already read). An install that is already
    up to date only downloads `channel.json`.
  - `GetInstalledAsync` reads what an install was last updated to (version, channel, sequence, time) and whether a
    crash left an update half-applied.
  - `PatchAsync` brings an install folder to a release. `ScanAsync` reports what a patch would download, reuse and
    change, and whether there is enough free disk space, without changing anything. `VerifyAsync` hashes every
    file read-only. `RepairAsync` restores missing or damaged files.
- `PatchClientOptions`: `TrustedKeys` (`ParseTrustedKeys` accepts PEM or base64 public keys), `RequireSignature`
  (default `true`: a client without trusted keys throws, so unsigned channels need an explicit `false`),
  `ExpectedChannelId`, `MinimumChannelSequence`, `Formats` (the format plugins), `Retry`, `MaxConcurrency`, `MaxConcurrentRequests` (download
  requests in flight, default 6) and a custom `ManifestVerifier`.
- Storage providers: `HttpStorageProvider` (`supportsMultiRange` turns on multi-range requests) and
  `LocalStorageProvider` for a local folder.
- `PatchProgress` (a class with init-only properties) reports the phase, files and bytes done, bytes downloaded,
  copied from local files and resumed, and `OverallPercentage`, for a progress bar.
- Typed errors for launcher UIs, among them `ManifestVerificationException` (and its `ManifestSignatureException`,
  `ChannelMismatchException`, `StaleChannelException`, `InstallFollowsChannelException` and
  `ChannelBelowMinimumException`),
  `PatchDownloadException`, `InsufficientDiskSpaceException`, `InstallLockedException`,
  `InstallFilesInUseException` and `PendingCommitException`.
- A release can name the features it needs (`requires`). A launcher that does not know one gets `ClientTooOldException`
  (CLI: `client.tooOld`) before it downloads any game file, so it can update itself instead of reporting a damaged release. 1.0
  itself defines no such features.
- A minimal launcher sample in [`samples/MinimalLauncher`](samples/MinimalLauncher/README.md). It keeps the
  installed game playable when an update fails, and shows a launcher that updates itself from its own channel.

#### Resumable, crash-safe patching

- Downloads are verified and staged in `.chunkferry/staging/` inside the install folder. Staging progress is saved
  every 16 MiB or 2 seconds and when the update is cancelled, so running the patch again downloads only what is
  missing. A killed process or a power cut loses only about the last 16 MiB or 2 seconds of downloads.
- All staged data is flushed to disk before the commit starts, also when nothing had to be downloaded.
- Files are replaced by renames listed first in a commit journal (`.chunkferry/journal.json`). If the process dies
  during the commit, the next run finishes it first, so no file is left half old and half new. A downloaded file that another
  program (such as a virus scanner) removes before it is installed is reported, and the next run downloads it again.
- Before downloading, the client checks that the disk has room for the staged data plus 64 MiB. On Windows and Linux an
  interrupted update counts only the space its files really take.
- Failed requests are retried with exponential backoff and jitter (at most 30 seconds between tries). The download gives
  up after 5 rounds in a row that deliver nothing, so a slow or dropping link can still finish a large patch.
- A stalled response counts as failed after 30 seconds without data (`HttpStorageProvider.IdleTimeout`). Redirects are
  followed up to five times, never from `https` to `http`.
- Downloads use HTTP/1.1. A launcher that passes its own `HttpClient` can choose HTTP/2 with
  `DefaultRequestVersion`. Error messages leave out the query string and user info of a URL, which may hold credentials.
- `MaxConcurrentRequests` above 10 takes effect: the built-in HTTP client no longer stops at 10 connections.
- On Linux and macOS an updated file keeps the permissions of the file it replaces, and commits are made durable with a
  directory fsync.
- An install lock keeps two patchers out of the same folder. On Windows, files held open by the running game are
  reported before anything is changed.
- An update is refused when a symbolic link or junction sits inside `.chunkferry/`, so the client cannot be led to write
  outside the install folder.

#### Managed set and repair

- A release changes only the files it lists, plus the files matched by the owner's include and exclude rules
  (presets `uo-pack` and `vanilla-uo`). Nothing outside that managed set is read for repair, written or deleted,
  apart from the client's own `.chunkferry/` folder, so player settings and override files survive every update.
- Manifest paths are validated before use: no `..`, absolute or drive paths, alternate data streams or reserved
  device names, nothing longer than 1,024 characters, and nothing that resolves outside the install folder. One bad path rejects the whole manifest.
  So do two paths that differ only in letter case or in how an accent is encoded (Unicode normalization), which Windows
  or macOS cannot store side by side; `build` refuses them too.
- Per-file update strategies: `Delta` for every file by default, plus `CreateOnly` and `UpdateIfNotModified` for files
  the player may edit. `AlwaysCompressed` and `HashCheck` are still accepted and mean the same as `Delta`.
  `ReleaseBuildOptions.MinDeltaSize`, `ReleaseBuildOptions.CompressedMediaExtensions` and the workspace setting
  `minDeltaSize` never changed what players download and are gone; an old workspace file that has it still loads.
- Files removed from a release are deleted from players' installs, also when a player skips versions, and the
  folders those deletes empty are removed. That includes a file whose path was a folder in a release the player
  skipped. Only files the client installed itself and that are unchanged since are deleted; a file the player edited or
  added is kept, also when they edit it while the update is downloading, or after a crash and before the next run
  finishes the update.
- A file renamed only in letter case (`Art.bin` to `art.bin`) or Unicode form no longer leaves its old name behind on Linux,
  also when the update was interrupted and a downloaded file was damaged meanwhile.
- A damaged `.chunkferry/chunkcache.bin` is always noticed and rebuilt. Before, a wrong hash in it could make an unchanged
  `UpdateIfNotModified` file look edited, so that it was not updated.
- `repair` (and `RepairAsync`) re-hashes every managed file, restores the ones that are missing or damaged, and
  leaves unmanaged files byte-for-byte unchanged. Player-edited files are kept unless the player asks to restore them
  (`--restore-modified`, `RepairOptions.RestoreModified`).

#### Format plugins

- `ChunkFerry.Formats.Uop` (`uop-v1`, `UopFormat`): the stored data of each entry of a vanilla UO `.uop`
  container is a unit (per-entry headers, which a repack rewrites, are kept apart), so unchanged entries are copied
  from the player's own file even when the entries around them moved.
- `ChunkFerry.Formats.UoPack` (`uopack-v1`, `UoPackFormat`): ModernUO client packs; each Kind 3 zstd frame and each
  compressed record-store record is a unit.
- Installed files are always byte-identical to the published ones. A launcher without a plugin still installs
  correct files and only downloads more (warning `format-not-registered`).
- A pack file of a kind, version or record codec the plugin does not know is chunked as a plain file.
- `IFormatPlugin` and `FormatRegistry` in the SDK for registering plugins.
- Measurements on real client packs are in [`docs/contributing/benchmarks.md`](docs/contributing/benchmarks.md).

#### Owner tool (`chunkferry` CLI and TUI)

- `chunkferry analyze <new> [<old>]` shows which files make an update large, and `build` warns about files compressed as one
  stream or almost entirely changed.
- Commands: `init` (with `--quickstart`: empty folder to a signed, published channel in one step, and
  `--clear-credentials`), `status`, `files` (`set-strategy`, `add`, `remove`), `versions cleanup`, `build`,
  `publish`, `promote`, `republish`, `keygen`, `key export`, `key import`, `sign`, and the player-side tools `patch`, `repair`, `scan` and
  `verify`, which run the SDK exactly as a launcher would. They fail closed: `--trusted-key` is required unless
  `--allow-unsigned` is given, and `--channel-id` pins the expected channel.
- `publish` warns (`publish.unknownLiveVersion`) when the live release was not published from this workspace, for example on a
  build server that starts from a fresh copy: files deleted since then would stay in installs made by version number.
- Versions only go forward. `republish <version> --as <new version>` takes back a release: it publishes the files of an
  earlier version as a new one, deletes what later versions added, and copies bundles inside the bucket instead of uploading
  them again. `publish` refuses a version that was live before (`publish.wasLive`). Files taken from the bucket must be exactly
  what this workspace published as that version.
- `build` refuses a source folder that holds a private key which could sign releases, or a key backup
  (`build.privateKeyInSource`); `--allow-private-keys` releases a key the game itself needs.
- `promote` lists the files that only the target channel has as deleted, and `build` after a `promote` also deletes the files
  of the channel's version before it.
- `tui` (or `chunkferry` with no arguments in a terminal) opens a terminal UI that calls the same services as the
  commands.
- Publishes to S3-compatible storage (Cloudflare R2, AWS S3 and others) or to a local folder (`dir:<folder>`).
  `channel.json` is uploaded last, so players never see a version whose files are not all uploaded. Bundles are checked
  before anything is uploaded, so a file damaged on the owner's disk is never published, and a publish cut off just
  before `channel.json` leaves the old one valid.
- Publish credentials come from the `CHUNKFERRY_S3_*` environment variables or a stored credentials file
  (DPAPI-encrypted on Windows, `0600` on Linux and macOS). S3 uploads use a built-in request signer, with no AWS SDK
  dependency.
- Where to publish comes only from the workspace's publish profile. `CHUNKFERRY_S3_ENDPOINT`, `_BUCKET`, `_PREFIX` and
  `_PUBLIC_URL`, which earlier release candidates accepted and then ignored, are gone.
- A channel without storage says so: `publish` and `republish` stop with `publish.profileMissing` or
  `republish.profileMissing` before they ask for credentials, and `init` no longer writes a made-up bucket.
- The launcher code that `init --quickstart` prints sets `ExpectedChannelId`, and adds the UO format plugins only when the
  release has such files.
- Temporary AWS credentials work too (`CHUNKFERRY_S3_SESSION_TOKEN`), so a GitHub Actions role can publish without stored
  AWS keys. If they expire during a publish, the error says so.
- Cancelling `publish` during a large upload removes the parts already uploaded.
- Global `--json` output with stable error and warning codes, and documented exit codes. See the
  [CLI reference](docs/cli-reference.md) and [troubleshooting](docs/troubleshooting.md).

#### Release artifacts

- NuGet packages `ChunkFerry.Common`, `ChunkFerry.SDK`, `ChunkFerry.Formats.Uop` and `ChunkFerry.Formats.UoPack`
  (net11.0), with SourceLink, symbol packages (`.snupkg`) and XML documentation.
- Self-contained NativeAOT `chunkferry` binaries for win-x64, win-arm64, linux-x64 and linux-arm64, each
  with a separate `-symbols` archive, and `SHA256SUMS.txt` to verify the downloads. The Linux binaries need glibc
  2.35 or later (Ubuntu 22.04, Debian 12); musl (Alpine) is not supported.
- There is no macOS binary yet: the CLI can be [built from source](docs/quickstart.md#macos) there, but this
  version has not been fully tested on macOS.

[Unreleased]: https://github.com/modernuo/ChunkFerry/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/modernuo/ChunkFerry/releases/tag/v1.0.0
