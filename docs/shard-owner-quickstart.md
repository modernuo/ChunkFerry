# Shard owner quickstart

This guide takes you from an empty folder to a published, signed update channel that your players' launcher can
patch from. It uses only the `patchsync` tool. Every command output below is from a real run (Windows, paths
shortened to `C:\work`, progress lines trimmed).

1. [Before you start](#before-you-start)
2. [Download and verify patchsync](#download-and-verify-patchsync)
3. [Try it on your machine](#try-it-on-your-machine)
4. [Publish to your CDN](#publish-to-your-cdn)
5. [The same in the TUI](#the-same-in-the-tui)
6. [What you get](#what-you-get)
7. [Credentials](#credentials)
8. [Publishing the next version](#publishing-the-next-version)
9. [Promote and roll back](#promote-and-roll-back)
10. [CI and scripts](#ci-and-scripts)

## Before you start

You need:

- A 64-bit Windows (x64 or Arm64), Linux (x64 or Arm64) or macOS (Apple silicon) machine. `patchsync` is a single
  self-contained executable; nothing else has to be installed. On Linux it needs glibc 2.35 or later (Ubuntu 22.04,
  Debian 12, RHEL 10 or newer; check with `ldd --version`). musl distributions such as Alpine are not supported.
- A folder with your game files exactly as players should have them (for example a ModernUO client folder, or the
  output of your pack converter).
- For players: an S3-compatible bucket with a public URL in front of it. Cloudflare R2 is the reference host. See
  the hosting guides: [Cloudflare R2](hosting-cloudflare-r2.md), [AWS S3 + CloudFront](hosting-aws-s3-cloudfront.md),
  [Bunny](hosting-bunny.md). You can do the whole quickstart against a local folder first and add the bucket later.

## Download and verify patchsync

Each release on GitHub has one archive per platform and a `SHA256SUMS.txt`:

| Platform | Archive |
|---|---|
| Windows x64 / Arm64 | `patchsync-<version>-win-x64.zip`, `patchsync-<version>-win-arm64.zip` |
| Linux x64 / Arm64 | `patchsync-<version>-linux-x64.tar.gz`, `patchsync-<version>-linux-arm64.tar.gz` |
| macOS Apple silicon | `patchsync-<version>-osx-arm64.tar.gz` |

(The `-symbols` archives hold debug symbols; you do not need them.) Check the download against `SHA256SUMS.txt` before
you run it:

```bash
# Linux
sha256sum --ignore-missing -c SHA256SUMS.txt
# macOS: compare the printed hash with the line for your archive in SHA256SUMS.txt
shasum -a 256 patchsync-1.0.0-osx-arm64.tar.gz
```

```powershell
# Windows: compare with the line for your archive in SHA256SUMS.txt
(Get-FileHash .\patchsync-1.0.0-win-x64.zip -Algorithm SHA256).Hash.ToLower()
```

Unpack it and put `patchsync` (`patchsync.exe` on Windows) somewhere on your `PATH`. `patchsync --version` prints the
version and the commit it was built from, for example `1.0.0+<commit>`.

**Code signing.** The archives are not code-signed unless the release notes say so, so Windows SmartScreen and macOS
Gatekeeper may warn the first time you run the binary. The checksum is what proves the file is the one the release
built. On macOS you can clear the quarantine flag with `xattr -d com.apple.quarantine ./patchsync`. (This is about
the `patchsync` program itself; the releases you publish are always signed with your own key, see below.)

## Try it on your machine

`init --quickstart` does everything in one step: it creates a workspace, generates a signing key, builds your game
files into the first version (`1.0.0`) and publishes it. `--target dir:<folder>` publishes to a local folder instead
of a bucket, which is the quickest way to see the whole flow:

```
C:\work> patchsync init shard --quickstart --source ./game --target dir:./cdn
quickstart: init
quickstart: keygen
quickstart: build
quickstart: publish
Published prod/1.0.0 from the workspace at C:\work\shard.
  Channel URL: file:///C:/work/cdn/prod
  Signing key: C:\work\shard\patchsync-signing.key (b94d30723df84214, new)
  Public key:  MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAERLXfUAvziXKgvba8DNbP6sGNAdRSDeMQpLacHV5PEdemr4/LwnEqKVLb4h+gR1zInwFptBGMdIxum44KNtbmeQ==

Launcher configuration:
// PatchSync launcher setup: trust this key, read this channel.
// ... (the full snippet is shown under "What you get")
warning: C:\work\shard\patchsync-signing.key: Back up the private key C:\work\shard\patchsync-signing.key; never upload it. Without it you cannot publish updates players' launchers accept.
warning: C:\work\shard\patchsync-signing.key: The private key is protected for this Windows user only. For CI, create a portable key with 'patchsync keygen --plaintext' and pass its PEM text in PATCHSYNC_SIGNING_KEY.
```

| Option | Meaning |
|---|---|
| `shard` | The workspace folder to create (it holds the configuration, your signing key and the built versions). |
| `--source` | Your game files. Later builds read the same folder unless you pass `--source` again. |
| `--target` | `dir:<folder>` for a local folder, or the name of a publish profile (a bucket, see below). |
| `--version`, `--channel`, `--key` | Optional: the first version (default `1.0.0`), the channel (default `prod`), an existing private key to use. |

If a step fails, fix the cause and run the same command again: quickstart resumes, reusing the key and the build it
already made, and never overwrites anything.

Now patch an empty folder from that channel, the way a launcher would:

```
C:\work> patchsync patch --url ./cdn/prod --install ./install --trusted-key shard/patchsync-signing.key.pub.pem
Creating directory: C:\work\install
Signature verified against trusted key(s) b94d30723df84214
Patched to 1.0.0: 3 file(s) updated, 0 deleted.
Version:         1.0.0
Files updated:   3
Files deleted:   0
Downloaded:      341.9 KB in 1 request(s)
Reused locally:  0 B
Resumed:         0 B
Elapsed:         00:00:00
```

## Publish to your CDN

Set up your bucket and its public URL with the [hosting guide](README.md#hosting) for your CDN. Then give quickstart
the storage settings instead of `--target`:

```bash
patchsync init shard --quickstart --source ./game \
  --endpoint https://<account-id>.r2.cloudflarestorage.com --bucket my-shard --region auto \
  --public-url https://patch.example.com
```

The storage settings become the publish profile of every channel, and quickstart publishes to the default channel's
profile. When no credentials are found (see [credentials](#credentials)), a terminal session asks once for the
bucket's access key and secret at the publish step, then `Save the credentials to <store>? [Y/n]`, and quickstart
carries on, reusing the key and the build it already made. With `--json`, `--non-interactive` or `CI=true` there is
no prompt: quickstart stops at the publish step with exit 3 (`quickstart.stepFailed`, inner code
`credentials.missing`). Set `PATCHSYNC_S3_ACCESS_KEY` and `PATCHSYNC_S3_SECRET_KEY` first, or run the same command
again in a terminal; it resumes where it stopped. The channel URL your launcher uses is the public URL plus the
channel: `https://patch.example.com/prod/` (publish prints the full `channel.json` URL).

To add or change storage on an existing workspace, run `patchsync init --endpoint ... --bucket ... --public-url ...`
in it (`--reconfigure` to replace settings that are already there). The option values for each CDN are in its hosting
guide.

## The same in the TUI

`patchsync tui` (or `patchsync` with no arguments in a terminal) opens the terminal UI. In a folder without a
workspace it opens on the **Quickstart** screen; in a workspace that has not published anything yet, press `Q`
(Shift+Q) to get there. Press Enter for the quickstart form:

| Field | Same as |
|---|---|
| Workspace folder | the `init` folder |
| Game files folder | `--source` |
| Publish to | `--target` (`dir:<folder>` or a publish profile name) |
| First version | `--version` (empty: `1.0.0`) |
| Channel | `--channel` (empty: `prod`) |
| Signing key file | `--key` (empty: `patchsync-signing.key` in the workspace) |

The TUI runs the same service as the command line and shows the same result: the key id, the public key, the
channel URL and the launcher snippet. Storage and credentials are set from its Settings screen.

## What you get

Quickstart prints everything a launcher needs (with `--json` they are fields of `data`: `keyId`, `publicKeyBase64`,
`channelUrl`, `launcherSnippet`):

- **The public key** (`Public key:`), also saved as `patchsync-signing.key.pub.pem`. Ship it inside your launcher. It
  is not secret.
- **The key id** (`b94d30723df84214` above). Every signature names the key that made it by this id.
- **The private key** (`patchsync-signing.key`). It stays on your machine and is never uploaded. **Back it up now**:
  without it you cannot publish updates your launchers accept. See [signing and keys](signing-and-keys.md).
- **The channel URL**: where players' launchers read `channel.json`.
- **The launcher snippet**: C# setup code for the PatchSync SDK with your key and channel filled in:

```csharp
// PatchSync launcher setup: trust this key, read this channel.
// The format plugins come from the NuGet packages PatchSync.Formats.Uop and PatchSync.Formats.UoPack; they
// let a patch reuse unchanged .uop entries and pack frames/records instead of downloading whole files.
using PatchSync.Formats.Uop;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Client;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Storage;

var options = new PatchClientOptions
{
    TrustedKeys = PatchClientOptions.ParseTrustedKeys(["MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAERLXfUAvziXKgvba8DNbP6sGNAdRSDeMQpLacHV5PEdemr4/LwnEqKVLb4h+gR1zInwFptBGMdIxum44KNtbmeQ=="]),
    RequireSignature = true, // the default: refuse unsigned or tampered releases
    Formats = FormatRegistry.Empty.Add(new UopFormat()).Add(new UoPackFormat()),
};
// A local folder (testing). For players, upload it to your CDN and use its https URL with HttpStorageProvider.
var storage = new LocalStorageProvider("C:\\work\\cdn\\prod");
using var client = new PatchSyncClient(storage, options);
```

For a CDN, the storage line becomes
`var storage = new HttpStorageProvider(new Uri("https://patch.example.com/prod/"), supportsMultiRange: false);`.
Leave `supportsMultiRange` off unless you have tested multi-range requests on your host (see the hosting guides).

## Credentials

Publishing to a bucket needs its access key and secret. `patchsync` never writes them into the workspace. It looks
for them in this order:

1. **Environment variables**: `PATCHSYNC_S3_ACCESS_KEY` and `PATCHSYNC_S3_SECRET_KEY` (and optionally
   `PATCHSYNC_S3_ENDPOINT`, `PATCHSYNC_S3_BUCKET`, `PATCHSYNC_S3_REGION`, `PATCHSYNC_S3_PREFIX`,
   `PATCHSYNC_S3_PUBLIC_URL`). When any of them is set, the environment is used alone. Use this in CI, and on Linux
   and macOS.
2. **The credential store**, written only when you answer yes to `Save the credentials to <store>? [Y/n]` after
   `publish` (or `rollback`) asked for them in a terminal:
   - Windows: `%USERPROFILE%\.patchsync\credentials.protected`, encrypted with DPAPI so only your Windows user on this
     machine can read it.
   - Linux and macOS: `$XDG_CONFIG_HOME/patchsync/credentials.json` (default `~/.config/patchsync/credentials.json`).
     It is **not encrypted**: it is created with mode `0600` in a `0700` folder, and the CLI warns when you save it
     (`credentials.warning`). Prefer the environment variables.

The Cloudflare cache-purge token comes from `CLOUDFLARE_API_TOKEN`, else from the stored file; a token already in the
stored file is kept when `publish` saves new S3 credentials. To delete stored credentials:

```bash
patchsync init --clear-credentials
```

It warns when `PATCHSYNC_S3_*` variables are still set, because those keep supplying credentials.

## Publishing the next version

Change your game files, then build and publish a new version from inside the workspace folder. `build` reads the
source folder you gave quickstart, chunks it and compares it with the previous version; `publish` uploads the new
objects and switches `channel.json` last, so players never see a half-uploaded version.

```
C:\work\shard> patchsync build --version 1.0.1
build: complete 351014/351014
Built prod/1.0.1 (staged) in 0.1s
  Files:          3
  Managed:        exact (the listed files)
  Total size:     342.8 KB
  Unique chunks:  6
  After dedup:    342.8 KB
  Stored (zstd):  342.9 KB in 1 bundle(s)
  Signature:      signed (b94d30723df84214)
Delete entries computed against prod/1.0.0.
Next: patchsync publish --channel prod --version 1.0.1

C:\work\shard> patchsync publish --target dir:../cdn
Published prod/1.0.1: 4 uploaded (344.6 KB), 0 already there.
Signed by: b94d30723df84214
Manifest:     C:\work\cdn\prod\versions\1.0.1\manifest.json.zst
channel.json: C:\work\cdn\prod\channel.json
Players now receive this version.
```

With a bucket configured, `patchsync publish` needs no `--target`. Each channel has a version pattern in
`patchsync.workspace.json` (`versionPattern`); by default `prod` takes `1.2.3`, `beta` takes `1.2.3-beta.1` and `dev`
takes any name. Only `build` checks the pattern: `promote` and `publish` take a built version as it is, so a promoted
version keeps its name in the target channel unless you rename it with `--as` (the example below promotes `1.0.1` to
`beta` unchanged).

A player's next patch downloads only what changed:

```
C:\work> patchsync scan --url ./cdn/prod --install ./install --trusted-key shard/patchsync-signing.key.pub.pem
Signature verified against trusted key(s) b94d30723df84214
Scan against 1.0.1:
  Up to date:  1
  To update:   2
  To delete:   0
Update required: download about 117.5 KB in 1 request(s), reuse 225.4 KB locally, resume 0 B, needs 294.0 KB free (965.71 GB available).
Free space required, including the 64.0 MB margin: 64.3 MB.
Estimates assume no network faults, retries or multi-range fallback. Run 'patchsync patch' to apply the update.

C:\work> patchsync patch --url ./cdn/prod --install ./install --trusted-key shard/patchsync-signing.key.pub.pem
Signature verified against trusted key(s) b94d30723df84214
Patched to 1.0.1: 2 file(s) updated, 0 deleted.
Version:         1.0.1
Files updated:   2
Files deleted:   0
Downloaded:      117.5 KB in 1 request(s)
Reused locally:  225.4 KB
Resumed:         0 B
Elapsed:         00:00:00
```

`patchsync status` shows each channel's live version, and `status --versions` lists the built ones.

## Promote and roll back

**Promote** copies a built version into another channel as a staged version, for example to test on `beta` what you
will ship on `prod`, or the other way round. It is local only; `publish` then uploads it and signs it again:

```
C:\work\shard> patchsync promote --version 1.0.1 --from prod --to beta
Promoted prod/1.0.1 -> beta/1.0.1 (staged).
Next: patchsync publish --channel beta --version 1.0.1
```

Use `--as <version>` to give it another name in the target channel.

**Roll back** points a channel back at a version it published before. Only `channel.json` (and its signature) is
rewritten; nothing is deleted from the CDN, and the version's files must still be there:

```
C:\work\shard> patchsync rollback --to 1.0.0 --target dir:../cdn
Rolled back prod: 1.0.1 -> 1.0.0. Players now receive 1.0.0.
```

In a terminal you can leave out `--to`: `rollback` then shows the previous version and asks before it changes
anything.

## CI and scripts

Every command takes `--json`: it writes exactly one JSON object to stdout (`command`, `ok`, `exitCode`, `data`,
`error`, `warnings`) and never prompts. The process exit code equals `exitCode`, so scripts can branch on it; the
codes and their meanings are in the [exit-code table](cli-reference.md#exit-codes), and each one is explained in
[troubleshooting](troubleshooting.md). `--json`, `--non-interactive`, redirected input/output and `CI=true` all turn
prompts off; a missing input is then exit 2 or 3 instead of a question.

In CI, pass the bucket credentials and the signing key as secrets through the environment. The signing key variable
holds the PEM **text** of a portable key (`patchsync keygen --plaintext`), and it is used only when the workspace has
no `signing.keyPath`, so remove `keyPath` from the CI copy of `patchsync.workspace.json` (or pass `--key <file>`):

```bash
export PATCHSYNC_S3_ACCESS_KEY=...  PATCHSYNC_S3_SECRET_KEY=...   # from CI secrets
export PATCHSYNC_SIGNING_KEY="$SIGNING_KEY_PEM"                    # from a CI secret
patchsync build --version "$VERSION" --source ./game --json > build.json
patchsync publish --version "$VERSION" --json > publish.json
```

A player-side check in a script: `patchsync scan --url <channel-url> --install <folder> --trusted-key <pub.pem>
--fail-if-outdated` exits 7 when an update is pending.

Next: [hosting guides](README.md#hosting), [signing and keys](signing-and-keys.md),
[troubleshooting](troubleshooting.md), [CLI reference](cli-reference.md).
