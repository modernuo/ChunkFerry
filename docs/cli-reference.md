# ChunkFerry CLI reference

`chunkferry` is the owner tool ([design](contributing/design.md#owner-tool)): the command line is the API, and the TUI (`chunkferry tui`, or
`chunkferry` with no arguments in a terminal) is a thin shell over the same services.

```
chunkferry <command> [options]
```

| Group | Commands |
|---|---|
| Workspace | [`init`](#chunkferry-init), [`status`](#chunkferry-status), [`files`](#chunkferry-files), [`versions`](#chunkferry-versions-cleanup) |
| Release | [`analyze`](#chunkferry-analyze), [`build`](#chunkferry-build), [`publish`](#chunkferry-publish), [`promote`](#chunkferry-promote), [`republish`](#chunkferry-republish) |
| Keys | [`keygen`](#chunkferry-keygen), [`key export`](#chunkferry-key-export), [`key import`](#chunkferry-key-import), [`sign`](#chunkferry-sign) |
| Player-side tools | [`patch`](#chunkferry-patch), [`repair`](#chunkferry-repair), [`scan`](#chunkferry-scan), [`verify`](#chunkferry-verify) |
| UI | [`tui`](#chunkferry-tui) |

With no command: in a terminal the TUI opens (on `--workspace`, else the workspace found from the current folder);
otherwise help is printed and the exit code is 0. With `--json` and no command the result is exit 2,
`usage.noCommand`.

## Global options

Every command accepts these (they may come before or after the command name).

| Option | Meaning |
|---|---|
| `--workspace`, `-w <path>` | Workspace folder. Default: the current folder; the workspace is the nearest folder at or above it holding `chunkferry.workspace.json`. |
| `--json` | Write exactly one JSON object (the [envelope](#json-output)) to stdout and nothing else. Progress is silent. Implies `--non-interactive`. |
| `--non-interactive` | Never prompt. Also implied by `--json`, redirected stdin/stdout, or the environment variable `CI=true`. A missing required input is exit 2. |
| `--help`, `-h` | Help for the command (exit 0). Help is always text, also with `--json`: `--json --help` is the one exception to the one-envelope rule. |

Prompts that exist in a terminal session (and nowhere else): `publish` (and `init --quickstart` at its publish step)
asks for missing S3 credentials once and then whether to save them (see [credentials](#credentials)); `promote` asks before replacing an existing target version;
`republish` shows what it will publish and asks for confirmation (declining is exit 130, `cancelled`).

## Exit codes

| Code | Constant | Meaning |
|---|---|---|
| 0 | `Success` | The operation succeeded (possibly with warnings). |
| 1 | `Failure` | The operation failed. |
| 2 | `Usage` | Bad or missing arguments, an unknown option, an unknown command. |
| 3 | `NotConfigured` | No workspace, a corrupt or invalid `chunkferry.workspace.json`, missing credentials, or a configured key that cannot be loaded. |
| 4 | `VerificationFailed` | Signature, hash or release-validation failure. |
| 5 | `Network` | Network or storage failure after retries, or a network timeout (`network.timeout`). |
| 6 | `IntegrityMismatch` | `verify` found missing, damaged or outdated files. |
| 7 | `UpdatesPending` | `scan --fail-if-outdated` found pending updates. |
| 130 | `Cancelled` | Cancelled (Ctrl+C), or a confirmation declined. Nothing half-done is left live: `publish` writes `channel.json` last. |

The process exit code always equals the envelope's `exitCode`. An unexpected internal error is exit 1 with
`internal.unexpected` and its message only (with `--json`, still one envelope); set `CHUNKFERRY_DEBUG=1` to also get
the stack trace on stderr.

## JSON output

With `--json`, stdout holds one line: a JSON object, and nothing else (warnings and errors are inside it; stderr stays
empty). Property names are camelCase; enums are camelCase strings (`"status":"live"`, `"strategy":"alwaysCompressed"`);
null values are written, not omitted. The output is UTF-8: apostrophes, `<`, `>`, `&` and non-ASCII text are written as
is (`"Can't open 'Données'"`, never `\u0027`); quotes, backslashes and control characters are escaped.

The workspace's own files (`chunkferry.workspace.json` and the `.chunkferry/` state: `version.json`, `channel.json`,
`state.json`) write the same camelCase enum values, and refuse a `schemaVersion` other than 1. Strategy arguments on the command line (`files set-strategy *.uop alwayscompressed`) are
case-insensitive too. The release manifest on the CDN is a separate wire format and keeps its own casing.

```json
{"command":"<name>","ok":true,"exitCode":0,"data":{...},"error":null,"warnings":[]}
```

| Field | Type | Meaning |
|---|---|---|
| `command` | string | The command that ran (`chunkferry` for an error before any command was recognized). `init --quickstart` reports `init`. |
| `ok` | bool | `exitCode == 0`. |
| `exitCode` | int | See [exit codes](#exit-codes). |
| `data` | object or null | The command's result (below). May accompany a failure (for example `verify`'s mismatch list). |
| `error` | object or null | `{"code", "message", "hint", "inner"}`. `code` is stable and machine-readable (`workspace.notFound`, `credentials.missing`, `usage.invalid`, `cancelled`, ...; all of them: [error and warning codes](#error-and-warning-codes)). `hint` says what to do. `inner` is the code of the inner step's error for a composed operation (quickstart). |
| `warnings` | array | `{"code", "message", "path"}` for each non-fatal problem, e.g. `signing.unsigned`, `trust.unverified`, `signing.keyBackup`. |

A parse error with `--json`:

```json
{"command":"status","ok":false,"exitCode":2,"data":null,"error":{"code":"usage.invalid","message":"Unrecognized command or argument '--bogus'.","hint":"run 'chunkferry status --help'","inner":null},"warnings":[]}
```

Human output (without `--json`): the result on stdout; warnings (`warning: ...`), errors (`error: ...`, `cause: ...`,
`hint: ...`) and progress lines on stderr. Control characters (ANSI escapes included) are removed from everything
printed, since file names and messages can come from untrusted input; in single-line messages (warnings, errors,
progress, the live build view) line breaks become spaces, so a message cannot forge another line.

---

## `chunkferry init`

```
chunkferry init [folder] [--name <name>] [--channels <a,b>] [--channel <id>] [--key <file>]
               [--endpoint <url> --bucket <name> --public-url <url> [--region <r>] [--prefix <p>]] [--reconfigure]
chunkferry init [folder] --quickstart --source <folder> --target <dir:path|profile> [--version <v>] [--channel <id>] [--key <file>]
chunkferry init --clear-credentials
```

Creates a workspace in `folder` (default: `--workspace`, else the current folder), or updates the one already there
without overwriting it. Never stores secrets: credentials go to the credential store, and the private key stays a file.

| Option | Meaning |
|---|---|
| `folder` | Folder to make a workspace. |
| `--name`, `-n` | Project name. |
| `--channels` | Comma-separated channels of a new workspace. Default `prod,beta,dev`. |
| `--channel`, `-c` | The default channel. Default: the first of `--channels` (quickstart: `prod`). |
| `--key` | Private signing key file to record as `signing.keyPath`; its `.pub.pem` becomes a trusted key. A relative path starts at the workspace folder. With `--quickstart` the file must exist; leave `--key` out to create a new key. |
| `--endpoint` | S3 endpoint URL (http/https). Storage applies to every channel's publish profile. |
| `--bucket` | S3 bucket. |
| `--region` | S3 region. Default `auto` (Cloudflare R2). |
| `--prefix` | Key prefix inside the bucket. |
| `--public-url` | Public base URL players download from. |
| `--reconfigure` | Replace storage or signing settings that are already configured differently. |
| `--quickstart` | Empty folder to a signed, published channel in one step: init, keygen (unless a key exists), build, publish. Re-running resumes; nothing existing is overwritten. |
| `--source` | Quickstart: the game files. |
| `--target` | Quickstart: `dir:<folder>`, or a publish profile name. Required unless storage options are given (then the channel's profile). |
| `--version`, `-v` | Quickstart: the first version. Default `1.0.0`. |
| `--clear-credentials` | Delete the stored publish credentials (the file in [credentials](#credentials)) and do nothing else. Warns when `CHUNKFERRY_S3_*` variables are still set. |

Storage options given with `--quickstart` are applied first, then quickstart runs.

```json
{"command":"init","ok":true,"exitCode":0,"data":{"workspacePath":"C:\\shard\\ws","channel":"prod","alreadyExisted":false,"channels":["prod","beta"],"updated":true,"storageConfigured":false},"error":null,"warnings":[]}
```

`--clear-credentials`:

```json
{"command":"init","ok":true,"exitCode":0,"data":{"deleted":true,"store":"DPAPI-encrypted file C:\\Users\\me\\.chunkferry\\credentials.protected","environmentConfigured":false},"error":null,"warnings":[]}
```

Quickstart (`data` is the launcher hand-off: public key and channel URL):

```json
{"command":"init","ok":true,"exitCode":0,"data":{"workspacePath":"C:\\shard\\qs","keyId":"66346cb37ed57634","keyPath":"C:\\shard\\qs\\chunkferry-signing.key","publicKeyBase64":"MFkwEwYH...","channelUrl":"file:///C:/shard/qscdn/prod","launcherSnippet":"// ChunkFerry launcher setup: ...","channel":"prod","version":"1.0.0","keyReused":false,"buildReused":false},"error":null,"warnings":[{"code":"signing.keyBackup","message":"Back up the private key ...","path":"C:\\shard\\qs\\chunkferry-signing.key"}]}
```

## `chunkferry status`

```
chunkferry status [--channel <id>] [--versions] [--files <version>] [--manifest <path|url>]
```

The workspace and each channel's live version and pending work, the built versions, the files of a version, or a
manifest summary.

| Option | Meaning |
|---|---|
| `--channel`, `-c` | Only this channel (`--files`: default channel). |
| `--versions` | List built versions (newest first) with their status and sizes. |
| `--files` | List the files of a built version with their update strategy (`*` = set by hand). |
| `--manifest` | Summarize a `manifest.json.zst` or version folder (path, `file://` or http(s) URL). Needs no workspace. |

```json
{"command":"status","ok":true,"exitCode":0,"data":{"workspace":{"path":"C:\\shard\\ws","projectName":"ws","projectId":"ws","defaultChannel":"prod"},"channels":[{"id":"prod","displayName":"Prod","isDefault":true,"currentVersion":"1.0.0","publishedAt":"2026-12-07T16:06:50.6512127Z","manifestUrl":"https://cdn.example.com/prod/versions/1.0.0/manifest.json.zst","pending":[]}],"versions":[{"channel":"prod","version":"1.0.0","status":"live","builtAt":"2026-12-07T16:06:50.2766629Z","publishedAt":"2026-12-07T16:06:50.6512127Z","fileCount":3,"totalSize":250004,"uniqueChunks":5,"storedBytes":250057}],"files":null,"manifestInfo":null},"error":null,"warnings":[]}
```

Outside a workspace (exit 3):

```json
{"command":"status","ok":false,"exitCode":3,"data":null,"error":{"code":"workspace.notFound","message":"No ChunkFerry workspace (chunkferry.workspace.json) found in 'C:\\shard' or any parent folder.","hint":"run: chunkferry init","inner":null},"warnings":[]}
```

## `chunkferry files`

```
chunkferry files set-strategy <pattern> <strategy> [--channel <id>] [--version <v>] [--reason <text>]
chunkferry files add <pattern> [--strategy <strategy>]
chunkferry files remove <pattern>
```

Subcommands `chunkferry files set-strategy`, `chunkferry files add` and `chunkferry files remove`. Listing a version's
files is `status --files <version>`. Patterns are [`GlobPattern`s](#managed-rules); an invalid
one is exit 2 `files.invalidPattern`. Strategies: `Delta` (the default: updated whenever it differs), `CreateOnly`
(installed once, then never changed) and `UpdateIfNotModified` (updated only while the player has not edited it).
`AlwaysCompressed` and `HashCheck` are still accepted and do the same as `Delta`. `Delete` entries come only from
`build`.

- `set-strategy` changes the strategy of every matching file in one **built** version (default: the default channel's
  most recently built version). It rewrites that version's `manifest.json.zst` and drops its stale signature: `publish`
  signs and uploads it (warning `files.republish`). A rebuild resets these overrides; for a lasting change use
  `files add <pattern> --strategy <s>`. No match is exit 1 `files.noMatch`.
- `add` and `remove` edit the workspace's [managed rules](#managed-rules) (`defaults.managed`), from the next build on.
  `add` adds an include rule (with an optional strategy) and drops the same pattern from `exclude`; `remove` drops
  include rules with exactly that pattern and adds it to `exclude`. The result must pass the same validation as the
  config on load (`files.invalidRule`, exit 2, nothing written; for example `rules` mode needs an include rule).
  A workspace in `exact` mode (the default without rules: a release is exactly the source folder) has no rules: the
  first `files add` or `files remove` switches it to `rules` mode seeded with an include rule for `**` (default
  strategy) and then appends your rule, so every file that shipped before still ships (warning `files.rulesMode`;
  from then on, files you drop from the source are deleted from players' machines by the next release).
  Removing the last include rule is exit 2 `files.invalidRule`.
- `remove` makes the matching paths unmanaged (warning `files.unmanaged`): later releases neither ship nor delete
  them, so copies that earlier releases installed stay on players' machines.

| Option | Meaning |
|---|---|
| `pattern` | Glob over release paths, e.g. `*.uop`, `Data/**`, `/settings.json`. |
| `strategy` | `set-strategy`: the new strategy. |
| `--channel`, `-c` | `set-strategy`: channel. Default: the workspace's default channel. |
| `--version`, `-v` | `set-strategy`: built version. Default: the channel's most recently built. |
| `--reason` | `set-strategy`: recorded with the override. |
| `--strategy` | `add`: strategy for the files the rule includes. |

```json
{"command":"files set-strategy","ok":true,"exitCode":0,"data":{"channel":"prod","version":"1.0.0","pattern":"*.uop","changed":[{"path":"Data/map0LegacyMUL.uop","previous":"delta","strategy":"alwaysCompressed"}]},"error":null,"warnings":[{"code":"files.republish","message":"The manifest of prod/1.0.0 changed and its signature was dropped: publish it to sign and upload it; a rebuild resets these overrides.","path":null}]}
{"command":"files add","ok":true,"exitCode":0,"data":{"pattern":"Data/**","include":true,"changed":true,"mode":"rules","preset":null,"rules":[{"kind":"include","pattern":"**","strategy":null},{"kind":"include","pattern":"Data/**","strategy":null}],"exclude":[]},"error":null,"warnings":[{"code":"files.rulesMode","message":"The workspace switched to rules mode; all files remain included via '**'. Files you drop from the source from now on are deleted from players' machines.","path":null}]}
```

## `chunkferry versions cleanup`

```
chunkferry versions cleanup [--channel <id>] [--keep <n>] [--dry-run]
```

Deletes old local version folders of a channel to free disk space. Keeps the `--keep` most recent versions (by publish
time, else build time) and never deletes a version that is `Building`, `Staged`, `Publishing` or `Live`, the channel's
current version or one its history records as live (whatever its `version.json` says), a version whose `version.json`
is missing or unreadable, or one whose folder is locked by a running build. Remote objects and channel history are kept.
`republish` can retrieve a version from the remote when the workspace recorded its published manifest SHA-256.
Cleanup protects older published versions without that digest and warns with `versions.noManifestDigest`.
Back up those folders along with the channel history. Use `status --versions` to list versions.
(`versions check`, which compared the local and remote listings, needed S3 credentials and a full remote listing; it
is not part of v1.)

| Option | Meaning |
|---|---|
| `--channel`, `-c` | Channel. Default: the workspace's default channel. |
| `--keep`, `-k` | How many recent versions to keep. Default 10, at least 1. |
| `--dry-run` | List what would be deleted; delete nothing. |

```json
{"command":"versions cleanup","ok":true,"exitCode":0,"data":{"channel":"prod","keep":2,"dryRun":true,"deleted":[{"version":"1.0.0","status":"superseded","bytes":250311}],"protected":[],"bytesFreed":250311},"error":null,"warnings":[]}
```

## `chunkferry analyze`

```
chunkferry analyze <new> [<old>] [--top <n>]
```

Shows which files make an update large. `<new>` and `<old>` are folders with the game files of two versions; no workspace or key is
needed, and nothing is written. It cuts both versions as `build` does with its default chunk sizes, and lists the files that cost players most.
The download is an estimate, usually 10 to 20% too high because it compresses quickly. It leaves out the manifest and chunk list, and it does
not count [update packs](release-format.md#update-packs), which often make the real download much smaller.

`.boundaries` files are used; `defaults.boundaries` rules of a workspace are not. With only `<new>`, it lists the files that
are certainly compressed as one stream: gzip, xz, 7z, a single zstd frame, or a Unity bundle with LZMA data.
[Packaging game files](packaging-game-files.md) explains what to do about them.

| Option | Meaning |
|---|---|
| `<new>` | The game files of the new version. Required. |
| `<old>` | The game files players have now. |
| `--top` | The most files to list. Default: 20. |

Findings are warnings, with the same codes as in `build`; the exit code stays 0.

```json
{"command":"analyze","ok":true,"exitCode":0,"data":{"newFolder":"game-1.1","oldFolder":"game-1.0","files":2,"size":2272286,"estimatedDownload":1137691,"changedFiles":1,"addedFiles":0,"topFiles":[{"path":"data.gz","size":2272284,"download":1137691,"newShare":0.5006,"added":false,"cause":"compressed as one stream (gzip)"}]},"error":null,"warnings":[{"code":"build.compressedAsOne","message":"'data.gz' is compressed as one stream (gzip): a small change can make players download most of it again. Compress each asset on its own instead: https://chunkferry.dev/packaging-game-files","path":"data.gz"}]}
```

## `chunkferry build`

```
chunkferry build --version <v> [--source <folder>] [--channel <id>] [--key <file>] [--base <v|channel:v>] [--managed <preset>]
                [--notes <text>] [--tags <a,b>] [--force] [--allow-private-keys] [--dry-run]
                [--algorithm <name>] [--min-chunk <n>] [--avg-chunk <n>] [--max-chunk <n>]
```

Chunks (FastCDC) and bundles the game files into a staged version of the channel. Signs `manifest.json.zst` when a key is
configured (`signing.keyPath`, `--key` or `CHUNKFERRY_SIGNING_KEY`); without one the build is unsigned with warning
`signing.unsigned`. The external pack converter, when used, runs before `build`.

Format detection is always on: a file that a format plugin recognises from its path and first 64 bytes is chunked on
its container's unit boundaries and records the format id in the manifest. The CLI registers `uop-v1` (vanilla UO
`.uop` containers: one unit per entry's stored data) and `uopack-v1` (ModernUO client packs: Kind 3 zstd frames and compressed
record-store records). A recognised file whose structure the plugin cannot use (for example a pack file of an unknown kind) is
chunked exactly like any other file. A recognised file the plugin cannot read (a truncated or corrupt container) is
built as a plain file with warning `build.formatFallback`; the build still succeeds.

After building, it warns about files packed in a way that makes updates large (`build.compressedAsOne`, `build.mostlyChanged`), at most
five. These never fail a build; `"packagingWarnings": false` in the workspace's `defaults` turns them off.
[`analyze`](#chunkferry-analyze) shows the details.

| Option | Meaning |
|---|---|
| `--version`, `-v` | Version to build. Required. |
| `--source` | The game files. Default: the workspace's `defaults.inputPath`. |
| `--channel`, `-c` | Channel. Default: the workspace's default channel. |
| `--key` | Sign with this private key file instead of the workspace's. |
| `--base`, `-b` | Compare with this version (`version` or `channel:version`) in the report. When the channel has no earlier version in the workspace, deleted files are worked out against it too. |
| `--managed` | Managed-set preset `uo-pack` or `vanilla-uo`; replaces the workspace's `defaults.managed` for this build. |
| `--notes` | Release notes. |
| `--tags` | Comma-separated tags. |
| `--force` | Rebuild a version that already exists. |
| `--allow-private-keys` | Release private key files found in the source folder. Only for keys the game itself needs: every player can download them. |
| `--dry-run` | Validate and report what would be built; write nothing. |
| `--algorithm` | Advanced: chunking algorithm (`fastcdc-v1`). |
| `--min-chunk` | Advanced: minimum chunk size in bytes. |
| `--avg-chunk` | Advanced: average chunk size in bytes. |
| `--max-chunk` | Advanced: maximum chunk size in bytes. |

```json
{"command":"build","ok":true,"exitCode":0,"data":{"version":"1.0.0","files":3,"rawBytes":250004,"uniqueRawBytes":250004,"storedBytes":250057,"bundles":1,"signed":true,"keyId":"a0a915ed933501c5","channel":"prod","versionPath":"C:\\shard\\ws\\channels\\prod\\versions\\1.0.0","inputPath":"C:\\shard\\game","algorithm":"fastcdc-v1","uniqueChunks":5,"deleteEntries":0,"managedMode":"exact","managedRules":0,"previousRelease":null,"comparison":null,"durationSeconds":0.07,"keyIds":["a0a915ed933501c5"],"dryRun":false},"error":null,"warnings":[]}
```

## `chunkferry publish`

```
chunkferry publish [--version <v>] [--channel <id>] [--target <dir:path|profile>] [--force] [--key <file>] [--skip-channel-json]
```

Uploads a built version (bundles, chunk table, `manifest.json.zst`, then its `.sig`) and makes it current by writing
`channel.json` (and its `.sig`) last, so players never see a version whose objects are not all uploaded. Credentials: see [credentials](#credentials). In a terminal, missing credentials are asked for
once, followed by `Save the credentials to <store>? [Y/n]`; answering no uses them for this run only.

| Option | Meaning |
|---|---|
| `--version`, `-v` | Version to publish. Default: the channel's newest version (by build time) that is staged, or whose publish failed or was interrupted (so a re-run resumes it), and newer than the live version. A bare `publish` never moves a channel backwards: if the only candidates are not newer than the live version, it is exit 1 `publish.nothingStaged` naming them; publish one with `-v` if you mean it. A version that was live before and is not live now is always refused (exit 1 `publish.wasLive`); use [`republish`](#chunkferry-republish) to go back. |
| `--channel`, `-c` | Channel. Default: the workspace's default channel. |
| `--target` | `dir:<folder>` (a local mirror, tests, quickstart) or a publish profile name. Default: the channel's profile, which `init --endpoint ...` sets up. |
| `--force` | Re-upload everything, even over a different build already published as this version. Also replaces a file on the remote that is damaged but has the right size. |
| `--key` | Sign with this private key file instead of the workspace's. |
| `--skip-channel-json` | Upload the version but leave `channel.json` alone (stage now, publish again later to flip). |

```json
{"command":"publish","ok":true,"exitCode":0,"data":{"uploadedObjects":4,"skippedObjects":0,"uploadedBytes":251815,"channelJsonUrl":"https://cdn.example.com/prod/channel.json","channel":"prod","version":"1.0.0","remotePath":"prod/versions/1.0.0","manifestUrl":"https://cdn.example.com/prod/versions/1.0.0/manifest.json.zst","channelJsonUpdated":true,"signed":true,"keyIds":["a0a915ed933501c5"],"updatePacks":[],"copiedObjects":0},"error":null,"warnings":[]}
```

Before it uploads anything, `publish` reads the bundles it is about to upload and checks every chunk in them. A damaged one
is exit 4 `release.invalid`. With a matching remote manifest, `publish` can skip same-size bundles.
If the upload stops before the manifest arrives, a retry uploads the bundles again. Retry the original command
with the same options, including `--skip-channel-json` for an upload that should stay staged.

### Update packs

`publish` also makes an update pack from each of the last three versions published to the channel whose folders are still
in the workspace. Players on those versions then download patches for the changed data, and a small difference instead of
the full file and chunk lists. Making them reads both versions and compresses the patches, so publishing a large game
takes longer. Set how many with `defaults.updatePacks` in `chunkferry.workspace.json` (`0` turns them off). Players on older
versions, or with changed files, still update, with a larger download.

## `chunkferry promote`

```
chunkferry promote --version <v> --from <channel> --to <channel> [--as <v>] [--force]
```

Copies a built version into another channel as a staged version (local only; `publish` uploads and re-signs it). Files that
earlier versions of the target channel have and the promoted one does not are listed as deleted, as `build` does.

| Option | Meaning |
|---|---|
| `--version`, `-v` | The built version. Required. |
| `--from` | Source channel. Required. |
| `--to` | Target channel. Required. |
| `--as` | Version name in the target channel. Default: the same. A rename or a new delete entry rewrites `manifest.json.zst` and drops its stale `.sig`. |
| `--force`, `-f` | Replace an unpublished target version that already exists (a terminal session asks instead). Even with `--force`, a live name (`promote.targetLive`) or previously live name (`promote.wasLive`) is refused with exit 1. Use `--as` with a fresh name. |

```json
{"command":"promote","ok":true,"exitCode":0,"data":{"newVersion":"1.0.0","channel":"beta","sourceChannel":"prod","sourceVersion":"1.0.0","replaced":false},"error":null,"warnings":[]}
```

## `chunkferry republish`

```
chunkferry republish <version> --as <new version> [--channel <id>] [--target <dir:path|profile>] [--key <file>] [--dry-run]
```

Gives players the files of an earlier version again, by publishing them as a **new** version. Versions only go forward, so
this is how you take back a bad release. The source folder is not needed. File strategies, managed rules and metadata are
kept, and files that only later versions have are listed as deleted.

It then does what `publish` does: checks, signing, update packs, and `channel.json` last. Bundles that are already in the
bucket are copied there and not uploaded again (`copiedObjects`). If the storage cannot copy, they are uploaded. If the
folder of `<version>` is no longer in the workspace, or was rebuilt since, the remote manifest must match the
digest recorded when that version went live. For signed releases, its signature must also verify with a trusted key.

If interrupted after the new version was made, finish it with `chunkferry publish -c <channel> -v <new version>`
in the same workspace. Repeat any `--target` and `--key` options from the original `republish`.

| Option | Meaning |
|---|---|
| `<version>` | A version that was published to the channel and is not live. Required. |
| `--as` | The new version name. It must not exist yet. Names are not compared: choose one that is higher for your players. Required. |
| `--channel`, `-c` | Channel. Default: the workspace's default channel. |
| `--target` | As `publish --target`. |
| `--key` | Sign with this private key file instead of the workspace's. |
| `--dry-run` | Run the checks and show what would be published; write and upload nothing. |

```json
{"command":"republish","ok":true,"exitCode":0,"data":{"channel":"prod","sourceVersion":"1.0.0","version":"1.0.2","replacedVersion":"1.0.1","dryRun":false,"publish":{"uploadedObjects":7,"skippedObjects":0,"uploadedBytes":3120,"channelJsonUrl":"https://cdn.example.com/prod/channel.json","channel":"prod","version":"1.0.2","remotePath":"prod/versions/1.0.2","manifestUrl":"https://cdn.example.com/prod/versions/1.0.2/manifest.json.zst","channelJsonUpdated":true,"signed":true,"keyIds":["a0a915ed933501c5"],"updatePacks":[812,455],"copiedObjects":1}},"error":null,"warnings":[]}
```

`publish` is null for a dry run.

## `chunkferry keygen`

```
chunkferry keygen [--out <file>] [--plaintext] [--force]
```

Generates an ECDSA P-256 signing key pair: the private key at `--out`, the public key at `<out>.pub.pem`.

| Option | Meaning |
|---|---|
| `--out`, `-o` | Private key file. Default `./chunkferry-signing.key`. |
| `--plaintext` | Write a portable PEM. Otherwise the private key is DPAPI-protected on Windows (a `0600` PEM elsewhere). For CI, use a plaintext key and pass its PEM text in `CHUNKFERRY_SIGNING_KEY`. |
| `--force` | Overwrite existing key files. |

```json
{"command":"keygen","ok":true,"exitCode":0,"data":{"keyId":"a0a915ed933501c5","privatePath":"C:\\shard\\ws\\keys\\release.key","publicPemPath":"C:\\shard\\ws\\keys\\release.key.pub.pem","publicKeyBase64":"MFkwEwYH...","dpapiProtected":false},"error":null,"warnings":[]}
```

## `chunkferry key export`

```
chunkferry key export --out <file> [--key <file>] [--force]
```

Writes a password-protected backup of the signing key, which `key import` restores on any PC. The file is a standard
`ENCRYPTED PRIVATE KEY` PEM (AES-256), so OpenSSL can read it too. The command reads the file back before it reports
success.

The password needs at least 12 characters. A terminal asks for it twice; otherwise it comes from
`CHUNKFERRY_KEY_PASSWORD`. It is never an option, because options end up in shell history. Nobody can recover a lost password.

| Option | Meaning |
|---|---|
| `--out`, `-o` | Backup file to write (required). Choose another device; a backup beside the key gets warning `key.backupBesideKey`. |
| `--key`, `-k` | Private key file. Default: the workspace's `signing.keyPath`, else `chunkferry-signing.key`. |
| `--force` | Replace an existing backup file. |

```json
{"command":"key export","ok":true,"exitCode":0,"data":{"keyId":"a0a915ed933501c5","keyPath":"C:\\shard\\ws\\keys\\release.key","backupPath":"E:\\release.keybackup"},"error":null,"warnings":[]}
```

## `chunkferry key import`

```
chunkferry key import <backup> [--out <file>] [--plaintext] [--force]
```

Restores the private key from a backup, and writes its public key to `<out>.pub.pem`. The password is read as for
`key export`. The result is the same as [`keygen`](#chunkferry-keygen)'s.

| Option | Meaning |
|---|---|
| `backup` | The file `key export` wrote. |
| `--out`, `-o` | Private key file to write. Default: the workspace's `signing.keyPath`, else `chunkferry-signing.key`. |
| `--plaintext` | Write a portable PEM, for example for CI. Otherwise the key is DPAPI-protected on Windows (a `0600` PEM elsewhere). |
| `--force` | Replace an existing private key file, such as one copied from the old PC. A file whose `.pub.pem` is a different key is never replaced (`key.mismatch`). |

## `chunkferry sign`

```
chunkferry sign <path> [--key <file>]... [--add]
```

Signs `manifest.json.zst` or `channel.json` (or every such file under a folder), writing `.sig` beside each.

| Option | Meaning |
|---|---|
| `path` | A `manifest.json.zst`, a `channel.json`, or a folder holding them. |
| `--key`, `-k` | Private key file; repeat for several keys. Default: `CHUNKFERRY_SIGNING_KEY`. |
| `--add` | Keep the existing signatures and add these (key rotation). |

```json
{"command":"sign","ok":true,"exitCode":0,"data":{"signed":["ws/channels/prod/versions/1.0.0/manifest.json.zst.sig"],"keyIds":["a0a915ed933501c5"]},"error":null,"warnings":[]}
```

## Player-side tools

`patch`, `repair`, `scan` and `verify` run the SDK client against a channel, exactly as a launcher would.

```
chunkferry patch|repair|scan|verify --url <channel-root> --install <folder> (--trusted-key <file>... | --allow-unsigned)
                                   [--channel-id <id>] [--version <v>] [--multi-range]
```

| Option | Meaning |
|---|---|
| `--url`, `-u` | Channel root (holds `channel.json` and `versions/`): http(s) URL, `file://` URI or folder. Required. |
| `--install` | Installation folder. Required. Only `patch` creates it. |
| `--version` | Release to use. Default: `channel.json`'s current version. `patch`, `repair` and `scan` refuse it on an install that was updated from a channel, unless it is the installed release (`channel.versionRefused`, exit 4): use an empty folder for a specific version. |
| `--trusted-key` | Public key file (PEM or DER) trusted to sign releases and `channel.json`; repeatable. Required unless `--allow-unsigned`: without either the command fails with `trust.keyRequired` (exit 3) before any request. |
| `--allow-unsigned` | Use releases without checking signatures, even with `--trusted-key` (unsigned development channels only; warning `trust.unverified`). |
| `--channel-id` | Refuse a `channel.json` that names another channel (`channel.mismatch`, exit 4). Recommended, for example `--channel-id prod`. |
| `--multi-range` | The CDN answers multi-range requests (fewer requests). |

### `chunkferry patch`

Updates the installation to the release. Every chunk and file is SHA-256-verified before commit; an interrupted
update resumes.

Warnings from the local index, in `patch`, `repair` and `scan` (the installed files are still byte-identical to the
release; only delta efficiency is lost). `format-plugin-failed` names the file in `path`; `format-not-registered` has no
`path` (it concerns a format, named in the message). All codes: [patch warnings](#patch-warnings).

| Code | Meaning |
|---|---|
| `format-not-registered` | The release cut files with a format this client does not have; they are indexed as plain files. Reported once per format id, with no `path`. |
| `format-plugin-failed` | A format plugin failed on a local file (an exception or a chunk list that does not cover the file); the file is indexed as a plain file and not cached, so the plugin is tried again next time. |

```json
{"command":"patch","ok":true,"exitCode":0,"data":{"version":"1.0.0","trustedKeyIds":["a0a915ed933501c5"],"message":"Patched to 1.0.0: 3 file(s) updated, 0 deleted.","filesCommitted":3,"filesDeleted":0,"bytesDownloaded":250057,"bytesFromLocal":0,"bytesResumed":0,"requestCount":1,"elapsedSeconds":0.122},"error":null,"warnings":[]}
```

### `chunkferry repair`

Re-hashes every managed file and restores the ones that are missing or damaged.

| Option | Meaning |
|---|---|
| `--restore-modified` | Also restore `UpdateIfNotModified` files the player edited (`CreateOnly` files are always kept). |

```json
{"command":"repair","ok":true,"exitCode":0,"data":{"patch":{"version":"1.0.0","trustedKeyIds":["a0a915ed933501c5"],"message":"Every managed file matches 1.0.0; nothing to repair.","filesCommitted":0,"filesDeleted":0,"bytesDownloaded":0,"bytesFromLocal":0,"bytesResumed":0,"requestCount":0,"elapsedSeconds":0.066},"filesVerified":3,"repaired":[],"kept":[],"deleted":[],"restoreModified":false},"error":null,"warnings":[]}
```

### `chunkferry scan`

What the next patch would download, reuse and change, from the same plan `patch` executes (the dry run).

| Option | Meaning |
|---|---|
| `--details`, `-d` | List the files that would change. |
| `--fail-if-outdated` | Exit 7 when the installation is not up to date (for scripts). |

```json
{"command":"scan","ok":true,"exitCode":0,"data":{"version":"1.0.0","trustedKeyIds":["a0a915ed933501c5"],"upToDate":true,"filesUpToDate":3,"filesToUpdate":0,"filesToDelete":0,"filesSkipped":0,"wireBytes":0,"requestCount":0,"bytesFromLocal":0,"bytesAlreadyStaged":0,"stagingBytesRequired":0,"freeSpaceBytes":1054323187712,"freeSpaceRequiredBytes":0,"recoveredInterruptedCommit":false,"changes":[]},"error":null,"warnings":[]}
```

### `chunkferry verify`

Hashes every managed file against the release (read-only; `repair` fixes). Exit 6 when files are missing, damaged or
outdated.

```json
{"command":"verify","ok":true,"exitCode":0,"data":{"version":"1.0.0","trustedKeyIds":["a0a915ed933501c5"],"checked":3,"passed":3,"allowed":[],"outdated":[],"mismatched":[]},"error":null,"warnings":[]}
```

## `chunkferry tui`

```
chunkferry tui [--workspace <path>]
```

Opens the terminal user interface on the workspace. Without a workspace it opens on the Quickstart screen (the same
service as `init --quickstart`). It has no `--json` output (exit 2).

---

## Credentials

Publishing to S3-compatible storage needs an access key and secret. They are looked up in this order:

1. The environment: `CHUNKFERRY_S3_ACCESS_KEY`, `CHUNKFERRY_S3_SECRET_KEY` (and optionally
   `CHUNKFERRY_S3_SESSION_TOKEN`, and `CHUNKFERRY_S3_REGION` for a publish profile without a region). When any is set,
   the environment is used alone. This is the CI path, and the recommended one on Linux and macOS. The session token is for
   [temporary AWS credentials](hosting-aws-s3-cloudfront.md#temporary-credentials); the standard `AWS_*` variables are
   not read.
2. The credential store file, written only when you answer yes to the prompt in `publish`:
   - Windows: `%USERPROFILE%\.chunkferry\credentials.protected`, encrypted with DPAPI for the current user.
   - Elsewhere: `$XDG_CONFIG_HOME/chunkferry/credentials.json` (default `~/.config/chunkferry/credentials.json`),
     unencrypted with mode `0600` in a folder with mode `0700` (an existing folder is tightened on save).

The endpoint, bucket, prefix and public URL always come from the publish profile in `chunkferry.workspace.json`, never
from the environment.

The Cloudflare purge token comes from `CLOUDFLARE_API_TOKEN`, else from the stored file.

To remove stored credentials run `chunkferry init --clear-credentials` (or delete that file). Credentials are never
written to the workspace.

## Managed rules

A release's managed set (D7) says which installed files the release owns: `patch` and `repair` may change or delete
only those. A workspace sets it in `chunkferry.workspace.json` under `defaults.managed`:

```json
"defaults": {
  "managed": {
    "preset": "vanilla-uo",
    "rules": [ { "kind": "include", "pattern": "Data/**", "strategy": "delta" } ],
    "exclude": [ "Mods/**" ]
  }
}
```

- `mode`: `exact` (exactly the files in the release) or `rules`. Default: `rules` when there is any rule, else `exact`.
- The rules are, in order: the preset's, then `rules`, then one exclude rule per `exclude` pattern. The last matching
  rule decides, so excludes win. `build --managed <preset>` replaces the whole `defaults.managed` for one build.
- Presets: `uo-pack` (exact) and `vanilla-uo` (everything except `Desktop/**`, `*.cfg`, `*.log`, `Logs/**`,
  `Screenshots/**`, `Data/Profiles/**`, `settings.json`).

Pattern syntax (`GlobPattern`; stricter than earlier versions, and an invalid pattern makes every workspace command
fail with exit 3 `workspace.invalid` naming the rule):

- Case-insensitive, over `/`-separated relative paths. `*` matches within one path segment, `?` one character, and a
  `**` segment whole segments (zero or more; one or more when it is the last segment).
- A pattern without `/` matches at any depth (`*.log`); a leading `/` anchors it to the install root (`/settings.json`).
- Rejected: `[`, `]`, `{`, `}`, `\`, `:`, `!`, and `.`, `..` or empty segments. At most 260 characters and 32 segments.

Deletion: the client never scans the install for unknown files. It deletes only (a) paths that an earlier release of
this channel listed and the new release no longer ships, while they are still inside the managed patterns (delete
entries, "tombstones", carried forward across releases so a version jump still removes them), (b) a previously
installed managed file that blocks a new managed path, and (c) a file it installed from the same channel that the new
release does not list at all, while it is inside the managed patterns. In every case it deletes a file only while its
content is exactly
what the client installed. A file the player edited or added is never deleted: an edited file you drop is kept with
warning `dropped-file-kept`, and one in the way of a new folder stops the update until the player moves it. Files in a
folder the client did not install (or whose `.chunkferry/state.json` was lost) are not deleted either. When a release changes only the letter case of a name (`Art.bin` to
`art.bin`), Linux players get the new file and lose the old one under the same conditions; on Windows and macOS both
names are one file, which stays. See [the managed set](contributing/design.md#managed-set).

## Content boundaries

For a file made of pieces (sprites, animations, models, map blocks), each uncompressed or compressed on its own, tell `build` where the pieces start. A
piece that moved then costs nothing, and a changed one costs only itself. Two ways:

- **A list beside the file.** For `art/sprites.bin`, have your tool write `art/sprites.bin.boundaries`: text, one start
  offset per line (bytes from the start of the file, ascending); lines starting with `#` are ignored. It is not shipped to
  players.
- **A rule for records of one size**, in `chunkferry.workspace.json`. The first matching rule is used, and a `.boundaries`
  file wins:

```json
"defaults": {
  "boundaries": [ { "pattern": "maps/*.bin", "recordSize": 65536, "headerSize": 512 } ]
}
```

A file compressed as a whole changes everywhere after its first change, so boundaries cannot help there; see
[packaging game files](packaging-game-files.md). Pieces smaller than 16 KiB are grouped. Offsets that do not fit the file fail the build. Without boundaries
ChunkFerry finds cut points by content, which already handles most files.

## Error and warning codes

Every `error.code` and `warnings[].code` the CLI writes. Codes are stable from 1.0: a code is never reused for a
different condition. Messages and hints are for people and may change. (A test compares these tables with the CLI
sources in both directions.)

`workspace.corrupt` vs `workspace.invalid`: *corrupt* means a workspace file does not parse as JSON, or names a value
this build does not know (for example an unknown strategy in a `version.json`); restore the file. *invalid* means
`chunkferry.workspace.json` parses but its content is wrong (an unknown managed preset, a bad rule); the message names
the field to fix. Both are exit 3.

### Errors

| Code | Exit | Meaning |
|---|---|---|
| `analyze.failed` | 1 | A file could not be read, or its `.boundaries` file does not fit it. |
| `analyze.folderNotFound` | 1 | A given folder does not exist. |
| `analyze.topInvalid` | 2 | `--top` is below 1. |
| `build.baseInvalid` | 4 | The base version's manifest (`build --base`) is empty or not a valid manifest. |
| `build.baseNotBuilt` | 1 | The base version has no `manifest.json.zst` (an incomplete build). |
| `build.baseNotFound` | 2 | The base version given with `--base` does not exist. |
| `build.failed` | 1 | The build failed (the message says why); nothing was staged. |
| `build.sourceMissing` | 2 | No source folder given and the workspace has no `defaults.inputPath`. |
| `build.sourceNotFound` | 1 | The source folder does not exist. |
| `build.privateKeyInSource` | 1 | The source folder holds a private key that could sign releases, or a key backup. Move it out, or pass `--allow-private-keys` if the game itself needs it. |
| `build.versionExists` | 1 | The version is already built in this channel; pass `--force` to rebuild it. |
| `build.versionInvalid` | 2 | The version is not a single path segment. |
| `build.versionMissing` | 2 | No `--version` given. |
| `build.versionPattern` | 2 | The version does not match the channel's `versionPattern`. |
| `cancelled` | 130 | Cancelled (Ctrl+C), or a confirmation was declined. |
| `channel.idInvalid` | 2 | `--channel-id` is not a valid channel id (1 to 128 printable ASCII characters, no space or `/`). |
| `channel.mismatch` | 4 | `channel.json` names a channel other than `--channel-id`; nothing was changed. |
| `channel.replayed` | 4 | `channel.json` has a lower `sequence` than the one this install was last updated from (an old file replayed, or a stale CDN cache); nothing was changed. |
| `channel.versionRefused` | 4 | `--version` names another release than the installed one, and the install follows a channel, so it only goes forward. Nothing was changed. Run again without `--version`, or use an empty folder. |
| `client.tooOld` | 1 | The release needs a newer `chunkferry` (or launcher): it uses features this version does not know. Nothing was changed. |
| `credentials.deleteFailed` | 1 | `init --clear-credentials` could not delete a saved credentials file. |
| `credentials.missing` | 3 | No S3 credentials (environment, saved file, or prompt). In a terminal, `publish`, `republish` and `init --quickstart` ask for them instead. |
| `files.editFailed` | 1 | `files set-strategy` could not change some of the matching files (the message lists them). |
| `files.invalidPattern` | 2 | The pattern is not a valid [managed-rule pattern](#managed-rules). |
| `files.invalidRule` | 2 | `files add`/`remove` would leave an invalid managed-set rule (the message says which). |
| `files.invalidStrategy` | 2 | `Delete` given as a strategy (delete entries come from `build`), or a strategy on an excluded pattern. |
| `files.noMatch` | 1 | No file of the version matches the pattern. |
| `files.versionNotFound` | 2 | The version is not built in the channel (or the channel has no built version). |
| `init.folderInvalid` | 2 | The workspace folder path is invalid. |
| `init.folderMissing` | 2 | No workspace folder given. |
| `init.invalidChannel` | 2 | No channel names, or a channel name with characters other than letters, digits, `-` and `_`. |
| `init.invalidStorage` | 2 | Incomplete or invalid storage options (`--endpoint`, `--bucket`, `--public-url`, ...). |
| `init.io` | 1 | The workspace could not be written. |
| `init.signingConfigured` | 2 | The workspace already signs with another key; pass `--reconfigure` to replace it. |
| `init.storageConfigured` | 2 | The publish profile already points at different storage; pass `--reconfigure` to replace it. |
| `install.diskFull` | 1 | Not enough free disk space for the update; nothing was downloaded. |
| `install.filesInUse` | 1 | Files to update are open in another program (is the game running?). |
| `install.incomplete` | 1 | Some replacements could not be installed. Retry `patch` or `repair` before starting the game. |
| `install.invalid` | 2 | The `--install` path is invalid. |
| `install.locked` | 1 | Another ChunkFerry operation (a launcher or the CLI) is using this install. |
| `install.missing` | 2 | No `--install` given. |
| `install.notFound` | 2 | The install folder does not exist (only `patch` creates it). |
| `install.pathConflict` | 1 | A file is in the way of a path the release needs (for example a folder where a file goes). |
| `install.pendingCommit` | 1 | An update was half-applied and could not be finished; the next run retries it. |
| `install.unsafeJournal` | 1 | The install's pending commit journal names paths outside the managed set (it was not written for this install); nothing was changed and the journal is kept. |
| `install.unsafePath` | 1 | A managed path runs through a symbolic link or junction inside the install, or something in `.chunkferry` is one; refused before anything was staged. Delete the link named in the message and run again. |
| `internal.unexpected` | 1 | An unexpected internal error; `CHUNKFERRY_DEBUG=1` prints the stack trace on stderr. |
| `key.backupUnreadable` | 4 | `key import`: the password is wrong, or the file is missing, damaged or not a key backup. |
| `key.exists` | 1 | `key export`, `key import`: the file already exists; pass `--force` to replace it. |
| `key.io` | 1 | `key export`, `key import`: the file could not be written or read back. |
| `key.mismatch` | 1 | `key import`: the public key at `--out` belongs to a different key; nothing was changed, even with `--force`. |
| `key.passwordTooShort` | 2 | `key export`: the password has fewer than 12 characters. |
| `key.pathInvalid` | 2 | `key export`: `--out` is the key file or its public key. |
| `keygen.exists` | 1 | The key file already exists (`keygen` never overwrites; pass `--force`). |
| `keygen.io` | 1 | The key pair could not be written. |
| `keygen.pathInvalid` | 2 | The key path is invalid. |
| `manifest.forbidden` | 5 | `status --manifest <url>`: the server refused access (HTTP 403). |
| `manifest.invalid` | 4 | `status --manifest`: the file is not a valid release manifest. |
| `manifest.invalidPath` | 2 | `status --manifest`: the path is invalid. |
| `manifest.notFound` | 1 | `status --manifest`: the file or URL does not exist. |
| `manifest.unreadable` | 1 | `status --manifest`: the file could not be read. |
| `network.cdnError` | 5 | A range request was not answered with exactly the requested bytes (a 200 full body, or a `Content-Range` or length mismatch), after retries. |
| `network.downloadFailed` | 5 | Some chunks could not be downloaded after retries; what was staged is kept and the next run resumes. |
| `network.failed` | 5 | A network or HTTP error after retries. |
| `network.timeout` | 5 | A network operation timed out (after retries). |
| `patch.failed` | 1 | `patch` failed for a reason not listed here (the message says why). |
| `patch.verificationFailed` | 4 | A staged file did not match its SHA-256 even after downloading it again; nothing was committed. |
| `promote.failed` | 1 | The promoted version could not be made (the message says why); nothing was changed. |
| `promote.io` | 1 | The promoted version could not be written. |
| `promote.notBuilt` | 1 | The source version has no `manifest.json.zst` or `version.json` (an incomplete build). |
| `promote.sameVersion` | 2 | Source and target are the same channel and version. |
| `promote.targetExists` | 1 | The target version exists; outside a terminal pass `--force` to replace it (a terminal asks). |
| `promote.targetLive` | 1 | The target version is live in its channel and is never replaced; promote under a new version. |
| `promote.versionInvalid` | 2 | The target version (`--as`) is not a single path segment. |
| `promote.versionNotFound` | 2 | The source version is not built in the source channel. |
| `promote.wasLive` | 1 | The target version was live before. Choose a fresh name with `--as`. |
| `publish.channelJsonFailed` | 5, 1 | Uploading `channel.json` failed (5 for a storage error). Retry with the original publish options. |
| `publish.notBuilt` | 1 | The version has no `version.json`; build it first. |
| `publish.nothingStaged` | 1 | The channel has no staged version to publish. |
| `publish.profileMissing` | 3 | The channel has no storage yet (use `--target dir:<folder>`, or set it up with `init --endpoint ...`), or `--target` names a publish profile the workspace does not have. |
| `publish.targetInvalid` | 2 | `--target dir:` has no folder path, or an invalid one. |
| `publish.targetUnreachable` | 5 | The publish target could not be read. |
| `publish.uploadFailed` | 5, 1 | Uploading the release failed (5 for a storage error); `channel.json` still points at the previous version. |
| `publish.versionConflict` | 1 | The target already holds this version with different content; publish a new version, or pass `--force`. |
| `publish.versionNotFound` | 2 | The version is not built in the channel. |
| `publish.wasLive` | 1 | The version was live before and another one is live now; use [`republish`](#chunkferry-republish). |
| `quickstart.channelLive` | 1 | The channel is already live; quickstart only publishes a channel's first version. |
| `quickstart.folderMissing` | 2 | No workspace folder given. |
| `quickstart.pathInvalid` | 2 | A path given to quickstart is invalid. |
| `quickstart.keyNotFound` | 2 | The file given with `--key` does not exist (a relative path starts at the workspace folder); nothing was created. |
| `quickstart.sourceMissing` | 2 | No `--source` given. |
| `quickstart.sourceNotFound` | 2 | The source folder does not exist. |
| `quickstart.stepFailed` | the step's | A quickstart step failed; `inner` holds that step's code, and the exit code is the step's. Run quickstart again to resume. |
| `quickstart.targetMissing` | 2 | No `--target` given. |
| `release.channelInvalid` | 4 | The channel's `channel.json` is not valid, so the current version cannot be determined. |
| `release.chunkCorrupt` | 4 | A downloaded chunk did not match its hash after retries; nothing was committed. |
| `release.invalid` | 4 | The release (manifest or bundle data) is not valid; for `publish`/`promote`, the built version is not. |
| `release.locked` | 1 | The version is being built or published by another process. |
| `release.notFound` | 1 | The CDN or channel folder has no such release or file. |
| `release.rejected` | 4 | The release manifest failed verification. |
| `release.signatureInvalid` | 4 | A signature does not match: the release may have been tampered with, or changed without being re-signed. |
| `release.signatureMalformed` | 4 | A `.sig` file is not a valid signature file. |
| `release.unsafePath` | 4 | The manifest names a path outside the install; nothing was written. |
| `release.unsigned` | 4 | A trusted key was given but the release is not signed. |
| `release.untrustedSigner` | 4 | The release is signed, but not by a key given with `--trusted-key`. |
| `release.versionInvalid` | 2 | `--version` is not a valid version name. |
| `repair.failed` | 1 | `repair` failed for a reason not listed here. |
| `republish.alreadyLive` | 1 | The version is already live. |
| `republish.failed` | 1 | The new version could not be made (the message says why); nothing was published. |
| `republish.io` | 1 | The new version could not be written. |
| `republish.notAvailable` | 1 | The version's files are neither in the workspace nor on the remote, or the workspace has no record to check the remote's against. |
| `republish.notTrusted` | 4 | The version on the remote is unsigned, its signature does not verify, or it is not the release this workspace published under that number; nothing was changed. |
| `republish.profileMissing` | 3 | The channel has no storage yet (use `--target dir:<folder>`, or set it up with `init --endpoint ...`), or `--target` names a publish profile the workspace does not have. |
| `republish.targetInvalid` | 2 | `--target dir:` has no folder path, or an invalid one. |
| `republish.targetUnreachable` | 5 | The target could not be read. |
| `republish.unknownVersion` | 1 | The version was never published to the channel. |
| `republish.versionExists` | 1 | The new version exists already, in the workspace or on the remote. |
| `republish.versionInvalid` | 2 | The new version (`--as`) is not a single path segment. |
| `republish.versionPattern` | 2 | The new version does not match the channel's `versionPattern`. |
| `scan.failed` | 1 | `scan` failed for a reason not listed here. |
| `scan.updatesPending` | 7 | `scan --fail-if-outdated`: the install is not up to date (the result is still in `data`). |
| `sign.failed` | 4 | Signing failed (for example an unusable key). |
| `sign.io` | 1 | A file could not be read or written while signing. |
| `sign.noTargets` | 1 | No `manifest.json.zst` or `channel.json` under the given folder. |
| `sign.pathMissing` | 2 | No file or folder to sign given. |
| `sign.pathNotFound` | 1 | The file or folder does not exist. |
| `signing.keyUnavailable` | 3 | The configured signing key cannot be loaded (for example the private key file is missing). |
| `signing.publicKeyInvalid` | 3 | The public key file cannot be read. |
| `signing.publicKeyMissing` | 3 | The private key exists but its `.pub.pem` does not (quickstart). As a warning: see below. |
| `trust.keyInvalid` | 3 | A `--trusted-key` file is not an ECDSA P-256 public key (PEM or DER). |
| `trust.keyRequired` | 3 | A player command got neither `--trusted-key` nor `--allow-unsigned`; nothing was requested. |
| `tui.busy` | 1 | TUI only: another operation is still running. |
| `tui.unexpected` | 1 | TUI only: an operation failed unexpectedly. |
| `url.invalid` | 2 | `--url` is not an http(s) URL, a `file://` URI or an existing folder. |
| `url.missing` | 2 | No `--url` given. |
| `usage.invalid` | 2 | A parse error: unknown option or argument, missing value, or an unknown subcommand. |
| `usage.noCommand` | 2 | `--json` without a command. |
| `verify.failed` | 1 | `verify` failed for a reason not listed here. |
| `verify.mismatch` | 6 | Files are missing, damaged or outdated (the list is in `data`). |
| `versions.deleteFailed` | 1 | `versions cleanup` could not delete a version folder. |
| `versions.invalidKeep` | 2 | `--keep` is less than 1. |
| `workspace.channelNotFound` | 2 | The workspace has no such channel. |
| `workspace.corrupt` | 3 | A workspace file does not parse, or names a value this build does not know (see above). The message names the file. |
| `workspace.invalid` | 3 | `chunkferry.workspace.json` parses but its content is invalid (see above). |
| `workspace.io` | 1 | Workspace state could not be written. |
| `workspace.manifestMissing` | 1 | `status --files`: the version has no manifest. |
| `workspace.notFound` | 3 | No `chunkferry.workspace.json` in the folder or any parent folder. |
| `workspace.unreadable` | 1 | A workspace file could not be read (I/O or permissions). |
| `workspace.versionInvalid` | 2 | The version name is not valid. |
| `workspace.versionNotFound` | 2 | The version is not built in the channel. |

### Warnings

| Code | Meaning |
|---|---|
| `build.compressedAsOne` | A file of 1 MiB or more is compressed as one stream, so a small change can cost most of it ([packaging](packaging-game-files.md)). |
| `build.mostlyChanged` | At least 90% of a file of 8 MiB or more is new compared with the previous version, and it hardly compresses. Often a sign of one compressed stream, encryption or a build that is not repeatable. |
| `build.formatFallback` | A format plugin could not read a file it detected; the file was built as a plain file. |
| `build.excludedWorkspacePaths` | The source folder contains the workspace's own files (config, state, keys); they were left out of the release. |
| `cdn.purgeFailed` | The Cloudflare cache purge after publishing failed; players may see the old `channel.json` until it expires. |
| `cdn.purgeSkipped` | No Cloudflare API token (`CLOUDFLARE_API_TOKEN`), so the cache was not purged. |
| `credentials.environment` | `init --clear-credentials`: `CHUNKFERRY_S3_*` environment variables are set and still supply credentials. |
| `credentials.warning` | A problem with the saved credentials file (for example its permissions, or a save that failed). |
| `files.republish` | `files set-strategy` changed a built manifest and dropped its signature: publish the version to sign and upload it. |
| `files.rulesMode` | `files add`/`remove` switched the workspace from the exact file list to rules mode (`**` keeps every file). |
| `files.unmanaged` | `files remove`: matching files are no longer managed from the next build on; installed copies stay. |
| `key.backupBesideKey` | `key export`: the backup is in the same folder as the key, so both can be lost together. |
| `patch.warning` | A patch warning the SDK reported without a code. |
| `publish.copyFailed` | Bundles of a republished version could not be copied on the remote, so they were uploaded from this PC. |
| `publish.unknownLiveVersion` | The release being replaced was not published from this workspace, so `build` could not list the files that were deleted since. Clients that update from the channel delete them anyway; installs by version number keep them. Keep the workspace's `channels/` folder between builds. |
| `publish.updatePackSkipped` | No update pack could be made from an earlier version (its folder is damaged or in use); players on it download more. |
| `quickstart.buildReused` | The version was already built; quickstart reused it. |
| `quickstart.keyReused` | The signing key already existed; quickstart reused it. |
| `signature.forbidden` | `status --manifest <url>`: the server refused the signature file (HTTP 403); reported as unsigned. |
| `signature.malformed` | `status --manifest`: the signature file is malformed. |
| `signing.ciKey` | The private key is protected for this Windows user only; for CI restore a backup as a portable key (`key import --plaintext`). |
| `signing.keyBackup` | Back up the private key with `key export`; never upload it. |
| `signing.keyPermissions` | The private key file is readable by other users. |
| `signing.publicKeyMissing` | `init --key`: the public key does not exist yet; builds fail until it does. |
| `signing.staleSignatureIgnored` | A `manifest.json.zst.sig` in the version folder was not made by this publish and was ignored. |
| `signing.unsigned` | The workspace has no signing key: the release was published unsigned. |
| `trust.unverified` | `--allow-unsigned`: the release was used without checking who published it. |
| `versions.noManifestDigest` | Cleanup kept a published version whose remote manifest cannot be checked against the workspace history. Back up its local folder. |
| `workspace.invalidVersion` | A channel's state lists an invalid version name; it was skipped. |

### Patch warnings

`patch`, `repair` and `scan` also pass on the SDK's warning codes (kebab-case). None of them means the install is
wrong: the files are still byte-identical to the release.

| Code | Meaning |
|---|---|
| `dropped-file-kept` | The release no longer has this file, but it was modified locally, so it was kept. Later updates leave it alone. |
| `changed-during-update` | The player created or edited this `CreateOnly` or `UpdateIfNotModified` file while the update ran, or before the next run finished an interrupted one, so it was kept. |
| `delete-target-is-directory` | A delete entry names a directory; directories are never deleted, so it was skipped. |
| `format-not-registered` | The release cut files with a format this client does not have; they are indexed as plain files (only delta efficiency is lost). Once per format id, with no `path`: the message names the format. |
| `format-plugin-failed` | A format plugin failed on the local file in `path` (an exception or a chunk list that does not cover the file); it is indexed as a plain file and not cached, so the plugin is tried again next time. |
| `link-in-path` | A pending move or delete runs through a symlink or junction, so it was skipped. |
| `multirange-unsupported` | `--multi-range` was given but the host did not honour a multi-range request; single-range requests are used from then on. |
| `no-base-hash` | An `UpdateIfNotModified` file differs from the release and there is no base hash to tell whether the player edited it, so it was kept. |
