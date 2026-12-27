# Troubleshooting

Every `chunkferry` command ends with an exit code, and every failure has a stable error code (`error.code` with
`--json`, or the `error:` line on stderr) plus a `hint:` that says what to do. This page explains each exit code and
the problems shard owners run into most. The tables of all exit codes and all error and warning codes are in the CLI
reference: [exit codes](cli-reference.md#exit-codes), [error and warning codes](cli-reference.md#error-and-warning-codes).

To see more:

- Add `--json` to get one machine-readable object with `error.code`, `error.message`, `error.hint` and `warnings`.
- Set `CHUNKFERRY_DEBUG=1` to print the stack trace of an unexpected error (`internal.unexpected`) on stderr.

## Exit codes

### exit 0: `Success`

The command did what you asked. It may still print warnings (`warning: ...`, or `warnings` in the JSON). Read them:
`signing.unsigned` means you just published a release no launcher can verify, and `trust.unverified` means a player
tool ran with `--allow-unsigned` and used a release without checking its signature.

### exit 1: `Failure`

The command ran but could not finish. The error code says why; common ones:

| Code | Cause | Fix |
|---|---|---|
| `build.versionExists` | That version is already built in the channel. | Build a new version, or pass `--force` to rebuild it. |
| `publish.nothingStaged` | No staged version newer than the live one. | `build` a new version first, or `publish -v <version>` to publish a specific one. |
| `publish.versionConflict` | The CDN already holds this version with different content. | Publish under a new version number; `--force` only if you know no player has fetched it. |
| `promote.targetLive` | `promote` would replace the live version of the target channel. | Promote under a new version name with `--as`. |
| `promote.wasLive` | The target version was previously live, even if cleanup removed its folder. | Choose a new name with `--as`. |
| `publish.wasLive` | The version was live before, and versions only go forward. | [Publish its files as a new version](quickstart.md#go-back-to-an-earlier-version). |
| `republish.notAvailable` | The local files are missing and the remote files are missing or cannot be checked against the original publish record. | Restore the original version folder from backup, or `build` its files as a new version. |
| `install.locked` | Another ChunkFerry process is using the install. | See [install locked](#install-locked). |
| `install.diskFull` | Not enough free space for the update. | See [not enough disk space](#not-enough-disk-space). |
| `install.filesInUse`, `install.pendingCommit` | The game, or a scanner, holds files open. | See [files locked by the game or antivirus](#files-locked-by-the-game-or-antivirus). |
| `install.incomplete` | A staged replacement disappeared or could not be installed. Other files may have changed. | Repeat `patch` or `repair` and wait for success before launching. |

### exit 2: `Usage`

The command line is wrong: an unknown option, a missing required value, an invalid version name, or an unknown command. Run
`chunkferry <command> --help`. With `--json` and no command at all you also get exit 2 (`usage.noCommand`).

### exit 3: `NotConfigured`

Something the command needs is not set up:

| Code | Cause | Fix |
|---|---|---|
| `workspace.notFound` | No `chunkferry.workspace.json` in the folder or any parent. | `cd` into the workspace, pass `--workspace <folder>`, or run `chunkferry init`. |
| `workspace.corrupt` | A workspace file does not parse. The message names it. | Restore the file from a backup or source control. |
| `workspace.invalid` | `chunkferry.workspace.json` parses but a value is wrong. | Fix the field the message names. |
| `credentials.missing` | No S3 credentials in the environment or the credential store, and no terminal to ask in. | Set `CHUNKFERRY_S3_ACCESS_KEY` and `CHUNKFERRY_S3_SECRET_KEY`, or run `publish` once in a terminal and save them. See [credentials](quickstart.md#credentials). |
| `signing.keyUnavailable` | The configured private key cannot be loaded (missing file, or a DPAPI key from another Windows user or machine). | Restore the key from your backup, or point `signing.keyPath` at it. |
| `publish.profileMissing`, `republish.profileMissing` | The channel has no storage yet, or `--target` names an unknown publish profile. | Run `chunkferry init --endpoint ... --bucket ... --public-url ...`, or use `--target dir:<folder>`. |
| `trust.keyInvalid` | A `--trusted-key` file is not an ECDSA P-256 public key. | Pass the `.pub.pem` file, not the private key. |
| `trust.keyRequired` | `patch`, `repair`, `scan` or `verify` got no `--trusted-key`. Player tools fail closed. | Pass `--trusted-key <file>.pub.pem` (`keygen` and `init --quickstart` write it). Only for an unsigned development channel, pass `--allow-unsigned`. |

### exit 4: `VerificationFailed`

Something did not verify, and this run changed none of the game's files. Downloaded data may stay in `.chunkferry/` for the
next run, and an earlier update that was interrupted while it was applied may have been finished first. Signature problems are covered under
[signature rejected](#signature-rejected). Other codes:

| Code | Cause | Fix |
|---|---|---|
| `release.chunkCorrupt`, `patch.verificationFailed` | Downloaded data did not match its SHA-256, even after downloading it again. | The files on the CDN are damaged or were changed after publishing. Build and publish a new version: that is the reliable fix. A plain `publish` does not repair them: it skips bundles the CDN already has with the right size. `publish --force` re-uploads the same version, but bundles, `chunks.bin.zst` and `manifest.json.zst` are cached as immutable for a year, so you must also purge that version's folder from the CDN cache, or players keep getting the damaged copy. |
| `release.invalid`, `release.rejected` | The manifest or its data is not a valid release. | Re-publish; check that nothing rewrites files on the CDN. |
| `release.invalid` from `publish` | The built version is damaged on this PC, for example a bundle with a changed byte. Nothing was uploaded. | Build it again with `build --force`, or as a new version if it was already published. Check the disk if it happens again. |
| `release.unsafePath` | The manifest names a path outside the install; nothing was written. | Check who can write to your bucket, then rebuild and re-publish the release. |
| `client.tooOld` | The release uses features this version of `chunkferry` or of the launcher does not know. The release is not damaged. | Update `chunkferry` or the launcher and run again. |
| `channel.mismatch` | `channel.json` at `--url` names another channel than `--channel-id`. | Check `--url`: it points at another channel's folder, or someone copied that channel's `channel.json` here. |
| `channel.replayed` | `channel.json` has a lower `sequence` than the one the install was last updated from. | A CDN cache or mirror serves an old copy: purge `channel.json` (it must be served `no-cache`). If nobody published, check who can write to your bucket. |
| `channel.versionRefused` | `--version` was used on an install that is updated from a channel. Such an install only goes forward. | Leave out `--version` to update from the channel, or install the version into an empty folder. |

### exit 5: `Network`

A network or storage request failed after retries (`network.failed`, `network.timeout`, `network.downloadFailed`,
`network.cdnError`, `publish.uploadFailed`, `publish.targetUnreachable`). Check the connection, the endpoint and the
credentials, then run the same command again:

- Retry `publish` with the same workspace, version, target, signing key and options. Keep `--skip-channel-json`
  for a staged upload. Until the remote has the matching manifest, a retry uploads the bundles again.
- `patch` resumes: chunks it already downloaded and verified are kept. If it was killed, about the last 16 MiB or
  2 seconds may be downloaded again.

If the message says that the session token has expired, the temporary AWS credentials are too old. Get new ones, set
`CHUNKFERRY_S3_ACCESS_KEY`, `CHUNKFERRY_S3_SECRET_KEY` and `CHUNKFERRY_S3_SESSION_TOKEN` again, and run the same command.

`network.cdnError` is different: the host answered, but not with the bytes asked for. See
[server ignores ranges](#server-ignores-ranges).

`network.timeout` also covers a download that stopped making progress for 30 seconds. A `network.failed` message
that says "Refused a redirect" or "Refused to follow redirect" means the host redirected an `https` URL to `http`,
or redirected more than five times; it is not retried. Fix the CDN or bucket rule that issues the redirect.

### exit 6: `IntegrityMismatch`

`verify` found managed files that are missing, damaged or outdated; the list is in the output (`data` with `--json`).
Run `chunkferry repair` with the same `--url` and `--install` to restore them.

### exit 7: `UpdatesPending`

`scan --fail-if-outdated` found that the install is not up to date. This is a result, not an error: scripts use it to
decide whether to run `chunkferry patch`.

### exit 130: `Cancelled`

You pressed Ctrl+C, or answered no to a confirmation. Nothing half-done is left live: `publish` writes
`channel.json` last, and an interrupted `patch` finishes or resumes on the next run.

## Common problems

### Signature rejected

`patch`, `repair`, `scan` and `verify` given `--trusted-key` (and every launcher with trusted keys) refuse a release
that is not signed by a trusted key. Exit 4, and nothing in the install is touched. Before failing, the tool fetches
the file and its `.sig` once more, in case a publish was in progress.

| Message (code) | Cause | Fix |
|---|---|---|
| `... is signed by an untrusted key ... (signed by key id <id>)` (`release.untrustedSigner`) | The release was signed by a key the client does not trust. | Compare the key id with your public key (`chunkferry keygen` and `init --quickstart` print it). Pass the right `.pub.pem`, or publish with the key your launchers trust. |
| `The signature on <file> is invalid ...` (`release.signatureInvalid`) | The file changed after it was signed: edited by hand, rewritten by a CDN rule, or tampered with. | Re-publish with `chunkferry publish`, which signs the exact bytes it uploads. Make sure no CDN feature rewrites JSON. |
| `The release is not signed (<file>.sig missing)` (`release.unsigned`) | The workspace had no signing key when it published. | Configure a key (`chunkferry init --key <file>`, or `CHUNKFERRY_SIGNING_KEY`) and publish again. |
| `The signature file <file>.sig is not valid` (`release.signatureMalformed`) | The `.sig` was damaged or is not a ChunkFerry signature file. | Re-publish. |

See [signing and keys](signing-and-keys.md) for key rotation and what each part of a signature means.

### Install locked

`install.locked` (exit 1): "Another ChunkFerry operation (a launcher or the CLI) is using this install." Only one
ChunkFerry process can work on an install at a time. The lock is the file `.chunkferry/lock` inside the install, held
open while the operation runs; the operating system releases it when that process exits, even after a crash, so a
leftover lock file does not block anything. Close the other launcher or CLI window and run again. On network drives
file locking is unreliable, so do not share one install between machines.

### Not enough disk space

`install.diskFull` (exit 1): "Not enough disk space: X needed, Y available. Nothing was downloaded." Before it
downloads anything, `patch` checks that the install's drive has room for the data it must stage plus a 64 MiB margin.
Free some space and run again. `chunkferry scan` shows the same numbers in advance:

```
Update required: download about 117.5 KB in 1 request(s), reuse 225.4 KB locally, resume 0 B, needs 294.0 KB free (965.71 GB available).
Free space required, including the 64.0 MB margin: 64.3 MB.
```

### Server ignores ranges

`network.cdnError` (exit 5), with a message such as `Range request bytes=<from>-<to> was answered with 200 (full
body); expected 206.` ChunkFerry downloads bundles with HTTP range requests and accepts only a `206 Partial Content` answer
whose `Content-Range` and length match exactly what it asked for, with no `Content-Encoding`. A host that ignores the
`Range` header, rounds ranges, or compresses the response is refused rather than trusted. Causes and fixes:

- A CDN or proxy feature compresses or transforms responses. Turn off compression and any "optimisation" for
  `bundles/`. See your [hosting guide](README.md#hosting).
- The origin or CDN does not support range requests for that path. Check with a test patch into an empty folder:
  `chunkferry patch --url <channel-url> --install <empty-test-folder> --trusted-key <key>.pub.pem`.
- `--multi-range` (or `HttpStorageProvider(uri, supportsMultiRange: true)` in a launcher) on a host that does not
  answer multipart range requests: ChunkFerry falls back to one range per request and reports
  `multirange-unsupported`. Leave multi-range off unless you have tested it on your host.

### Files locked by the game or antivirus

Updating replaces files in place, so it fails if another program holds them open: usually the running game, sometimes
an antivirus or backup tool scanning freshly written files.

- `install.filesInUse` (exit 1) can occur while checking an obsolete file or before committing an update.
  Close the game and run again. Previously downloaded data is kept.
- `install.pendingCommit` (exit 1): files were locked half-way through applying the update. Close the program and run
  `patch` (or `repair`) again; it finishes the update from its journal.

If a scanner keeps locking files, add the game folder to its exclusions or wait for its scan to finish.

### Resume after a crash

Every step is resumable, so after a crash, a power cut or a killed process you run the same command again:

- **`patch`**: downloaded chunks are verified and kept under `.chunkferry/staging/` in the install, and the switch to
  the new files is driven by a journal (`.chunkferry/journal.json`). The next run first finishes or undoes a
  half-applied update (the `patch: recovering` step), then downloads only what is still missing (about the last 16 MiB
  or 2 seconds before the crash may be downloaded again). No file is left
  half old, half new. Do not delete `.chunkferry/` while an update is pending: it holds that journal.
- For **`publish`**, repeat the original command with the same options. If **`republish`** already made its new
  version, resume with `publish -c <channel> -v <new version>` in the same workspace using the same target and key.
- **`init --quickstart`**: run it again with the same arguments; it reuses the key and the build it already made.

### Promote interrupted

`promote --force` replaces an existing version folder as a swap: it copies the promoted version to
`channels/<target>/.promote-<id>/`, moves the target version's files aside to
`channels/<target>/versions/.promote-backup-<id>/`, moves the copy in, then deletes both folders. If the process
dies during the swap (crash, power cut, killed), the backup stays and the version folder may be half replaced.
Nothing recovers this automatically. With no other `chunkferry` command running on the workspace:

- To keep the version as it was before the promote: delete everything in `channels/<target>/versions/<version>/`
  except `.build.lock`, move the contents of `.promote-backup-<id>/` into it, then delete `.promote-backup-<id>/`
  and `channels/<target>/.promote-<id>/`.
- To finish the promote instead: delete `.promote-backup-<id>/` and `channels/<target>/.promote-<id>/`, and run the
  same `chunkferry promote ... --force` again.

A backup only exists for a promote that replaced a version; nothing was published by the interrupted promote, so
players are not affected.

## Known limitations

These are known behaviours of 1.0, not bugs to report:

- **Exclusion is lexical.** Path rules and excludes compare path text. Symbolic links and Windows 8.3 short names
  (`PROGRA~1`) are not resolved, so a rule matches a path only as it is spelled.
- **Per-file strategies and exclude paths are globs.** `*` and `?` are wildcards, so a Linux or macOS file whose name
  contains a literal `*` or `?` cannot be matched exactly: a pattern naming it also matches its neighbours.
- **Only folders a delete empties are removed.** When a release removes a file, the client deletes the file and then
  the folders that delete left empty. A folder that still holds anything, such as a player's own file, stays, and so
  do the folders above it.
- **Tombstones never expire.** Delete entries for removed files are carried forward into every later release of the
  channel; the list only grows.
- **The first index reads format files twice.** The first time the client indexes an install, it reads files that a
  format plugin handles (`.uop` containers, client packs) twice, so that run is slower than later ones.
- **FIFO and device files are not managed.** ChunkFerry does not manage named pipes (FIFOs) or device files inside an
  install.
- **Files in use are detected on Windows only.** On Linux and macOS an open file does not block the check, so the update
  proceeds while the game runs.
- **Old versions on the CDN are never deleted.** Cleaning up the files of retired versions is manual.
- **Publish a channel from one place.** Two people or build jobs publishing the same channel at once can write the same
  `sequence`. See [CI and scripts](quickstart.md#ci-and-scripts).
- **The expected channel id is opt-in.** A launcher that does not set `ExpectedChannelId` accepts a `channel.json` signed
  with the same key for another channel (`prod` served at the `beta` URL).
- **A new install can be served an old release.** Replay protection is per install, so an install with no recorded
  `sequence` (new, or its `state.json` was lost) accepts an older, validly signed `channel.json`, unless the launcher sets
  [`MinimumChannelSequence`](sdk-integration.md#installs-only-go-forward). See the
  [threat model](signing-and-keys.md#threat-model).
- **Players can still run an old version.** They control their own PC and can restore old files. Game servers must check
  the client version themselves.
- **No warning when a recognised file is chunked as a plain file.** A `.uop` or pack file that a plugin recognises but
  cannot use (for example a damaged `.uop`) is still updated correctly, but downloads more, and `build` does not say so.
  Errors that make the plugin fail outright do warn (`build.formatFallback`).
- **The TUI publishes without asking again.** Submitting the Publish form publishes at once.
- **An interrupted `promote --force` is not recovered automatically.** It leaves a `.promote-backup-<id>` folder in
  the target channel's `versions/`; see [Promote interrupted](#promote-interrupted) for the manual recovery.
