# Quickstart

This guide takes you from an empty folder to a published, signed update channel that your players' launcher can
patch from. It uses only the `chunkferry` tool. Every command output below is from a real run (Windows, paths
shortened to `C:\work`, progress lines trimmed).

1. [Before you start](#before-you-start)
2. [Download and verify chunkferry](#download-and-verify-chunkferry)
3. [Try it on your machine](#try-it-on-your-machine)
4. [Back up the signing key](#back-up-the-signing-key)
5. [Publish to your CDN](#publish-to-your-cdn)
6. [The same in the TUI](#the-same-in-the-tui)
7. [What you get](#what-you-get)
8. [Credentials](#credentials)
9. [Publishing the next version](#publishing-the-next-version)
10. [Promote](#promote)
11. [Go back to an earlier version](#go-back-to-an-earlier-version)
12. [CI and scripts](#ci-and-scripts)

## Before you start

You need:

- A 64-bit Windows or Linux machine (x64 or Arm64). On macOS, [build it yourself](#macos). `chunkferry` is a single
  self-contained executable; nothing else has to be installed. On Linux it needs glibc 2.35 or later (Ubuntu 22.04,
  Debian 12, RHEL 10 or newer; check with `ldd --version`). musl distributions such as Alpine are not supported.
- A folder with your game files exactly as players should have them. Any game's files work.
- For players: an S3-compatible bucket with a public URL in front of it. Cloudflare R2 is the reference host. See
  the hosting guides: [Cloudflare R2](hosting-cloudflare-r2.md), [AWS S3 + CloudFront](hosting-aws-s3-cloudfront.md),
  [Bunny](hosting-bunny.md). You can do the whole quickstart against a local folder first and add the bucket later.

## Download and verify chunkferry

Each release on GitHub has one archive per platform and a `SHA256SUMS.txt`:

| Platform | Archive |
|---|---|
| Windows x64 / Arm64 | `chunkferry-<version>-win-x64.zip`, `chunkferry-<version>-win-arm64.zip` |
| Linux x64 / Arm64 | `chunkferry-<version>-linux-x64.tar.gz`, `chunkferry-<version>-linux-arm64.tar.gz` |

(The `-symbols` archives hold debug symbols; you do not need them.) Check the download against `SHA256SUMS.txt` before
you run it:

```bash
# Linux
sha256sum --ignore-missing -c SHA256SUMS.txt
```

```powershell
# Windows: compare with the line for your archive in SHA256SUMS.txt
(Get-FileHash .\chunkferry-1.0.0-win-x64.zip -Algorithm SHA256).Hash.ToLower()
```

Unpack it and put `chunkferry` (`chunkferry.exe` on Windows) somewhere on your `PATH`. `chunkferry --version` prints the
version and the commit it was built from, for example `1.0.0+<commit>`.

**Code signing.** The archives are not code-signed unless the release notes say so, so Windows SmartScreen may
warn the first time you run the binary. The checksum is what proves the file is the one the release built. (This is about
the `chunkferry` program itself; the releases you publish are always signed with your own key, see below.)

### macOS

There is no macOS download yet, and this version has not been fully tested there. With the
.NET SDK named in `global.json` and the Xcode command line tools installed, build it from a clone of the repository; the
program is `out/chunkferry`:

```bash
dotnet publish ChunkFerry.CLI -c Release --use-current-runtime -o out
```

## Try it on your machine

`init --quickstart` does everything in one step: it creates a workspace, generates a signing key, builds your game
files into the first version (`1.0.0`) and publishes it. `--target dir:<folder>` publishes to a local folder instead
of a bucket, which is the quickest way to see the whole flow:

```
C:\work> chunkferry init shard --quickstart --source ./game --target dir:./cdn
quickstart: init
quickstart: keygen
quickstart: build
quickstart: publish
Published prod/1.0.0 from the workspace at C:\work\shard.
  Channel URL: file:///C:/work/cdn/prod
  Signing key: C:\work\shard\chunkferry-signing.key (7cc2b317bbb68b54, new)
  Public key:  MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEjZQryZT7KMcs/wm/X9a2VW1MB1/PN8rNei7f/yjyYNp0GThm/G9ZhnscvW2R4p6PnC0jQlINRNnI/JqE+9Tv8w==

Launcher configuration:
// ChunkFerry launcher setup: trust this key, read this channel.
// ... (the full snippet is shown under "What you get")
warning: C:\work\shard\chunkferry-signing.key: Back up the private key C:\work\shard\chunkferry-signing.key; never upload it. Without it you cannot publish updates players' launchers accept. Before you ship a launcher, run: chunkferry key export --out <file on another device>
warning: C:\work\shard\chunkferry-signing.key: The private key is protected for this Windows user only. For CI, restore a backup of it as a portable key with 'chunkferry key import <backup> --out ci.key --plaintext' and pass its PEM text in CHUNKFERRY_SIGNING_KEY.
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
C:\work> chunkferry patch --url ./cdn/prod --install ./install --trusted-key shard/chunkferry-signing.key.pub.pem
Creating directory: C:\work\install
Signature verified against trusted key(s) 7cc2b317bbb68b54
Patched to 1.0.0: 3 file(s) updated, 0 deleted.
Version:         1.0.0
Files updated:   3
Files deleted:   0
Downloaded:      1.6 MB in 1 request(s)
Reused locally:  0 B
Resumed:         0 B
Elapsed:         00:00:00
```

## Back up the signing key

Do this before you give anyone a launcher. Launchers accept only releases signed with this key, and on Windows the
key file works only for your user on this PC. In the workspace, with a USB stick as `E:`:

```
C:\work\shard> chunkferry key export --out E:\shard.keybackup
```

It asks for a password (in a script, set `CHUNKFERRY_KEY_PASSWORD`). Keep the file and the password in different places.
On a new PC, `chunkferry key import E:\shard.keybackup` in the workspace restores the key. If you copied the whole
workspace there, the old key file came along but does not work: add `--force` to replace it. [Signing and keys](signing-and-keys.md#back-up-the-private-key)
also covers a spare key and [protecting the launcher](signing-and-keys.md#6-protect-the-launcher).

## Publish to your CDN

Set up your bucket and its public URL with the [hosting guide](README.md#hosting) for your CDN. Then give quickstart
the storage settings instead of `--target`:

```bash
chunkferry init shard --quickstart --source ./game \
  --endpoint https://<account-id>.r2.cloudflarestorage.com --bucket my-shard --region auto \
  --public-url https://patch.example.com
```

The storage settings become the publish profile of every channel, and quickstart publishes to the default channel's
profile. When no credentials are found (see [credentials](#credentials)), a terminal session asks once for the
bucket's access key and secret at the publish step, then `Save the credentials to <store>? [Y/n]`, and quickstart
carries on, reusing the key and the build it already made. With `--json`, `--non-interactive` or `CI=true` there is
no prompt: quickstart stops at the publish step with exit 3 (`quickstart.stepFailed`, inner code
`credentials.missing`). Set `CHUNKFERRY_S3_ACCESS_KEY` and `CHUNKFERRY_S3_SECRET_KEY` first, or run the same command
again in a terminal; it resumes where it stopped. The channel URL your launcher uses is the public URL plus the
channel: `https://patch.example.com/prod/` (publish prints the full `channel.json` URL).

To add or change storage on an existing workspace, run `chunkferry init --endpoint ... --bucket ... --public-url ...`
in it (`--reconfigure` to replace settings that are already there). If you published to a local folder until now, put
the version players should get in the bucket by naming it: `chunkferry publish --version 1.0.0`. The option values for
each CDN are in its hosting guide.

## The same in the TUI

`chunkferry tui` (or `chunkferry` with no arguments in a terminal) opens the terminal UI. In a folder without a
workspace it opens on the **Quickstart** screen; in a workspace that has not published anything yet, press `Q`
(Shift+Q) to get there. Press Enter for the quickstart form:

| Field | Same as |
|---|---|
| Workspace folder | the `init` folder |
| Game files folder | `--source` |
| Publish to | `--target` (`dir:<folder>` or a publish profile name) |
| First version | `--version` (empty: `1.0.0`) |
| Channel | `--channel` (empty: `prod`) |
| Signing key file | `--key` (empty: `chunkferry-signing.key` in the workspace) |

The TUI runs the same service as the command line and shows the same result: the key id, the public key, the
channel URL and the launcher snippet. Storage and credentials are set from its Settings screen.

## What you get

Quickstart prints everything a launcher needs (with `--json` they are fields of `data`: `keyId`, `publicKeyBase64`,
`channelUrl`, `launcherSnippet`):

- **The public key** (`Public key:`), also saved as `chunkferry-signing.key.pub.pem`. Ship it inside your launcher. It
  is not secret.
- **The key id** (`7cc2b317bbb68b54` above). Every signature names the key that made it by this id.
- **The private key** (`chunkferry-signing.key`). It stays on your machine and is never uploaded. **Back it up now**:
  without it you cannot publish updates your launchers accept. See [signing and keys](signing-and-keys.md).
- **The channel URL**: where players' launchers read `channel.json`.
- **The launcher snippet**: C# setup code for the ChunkFerry SDK with your key and channel filled in:

```csharp
// ChunkFerry launcher setup: trust this key, read this channel.
// NuGet packages: ChunkFerry.SDK
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Storage;

var options = new PatchClientOptions
{
    TrustedKeys = PatchClientOptions.ParseTrustedKeys(["MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEjZQryZT7KMcs/wm/X9a2VW1MB1/PN8rNei7f/yjyYNp0GThm/G9ZhnscvW2R4p6PnC0jQlINRNnI/JqE+9Tv8w=="]),
    RequireSignature = true, // the default: refuse unsigned or tampered releases
    ExpectedChannelId = "prod", // refuse another channel signed with the same key
};
// A local folder (testing). For players, upload it to your CDN and use its https URL with HttpStorageProvider.
var storage = new LocalStorageProvider("C:\\work\\cdn\\prod");
using var client = new ChunkFerryClient(storage, options);
```

For a CDN, the storage line becomes
`using var storage = new HttpStorageProvider(new Uri("https://patch.example.com/prod/"));`. The
[SDK integration guide](sdk-integration.md#the-patch-flow) shows the calls that update the game with this client.

When the release has Ultima Online `.uop` files or ModernUO client packs, the snippet also adds the
[format plugin](sdk-integration.md#install) for them. If you add such files in a later version, add the plugin to your
launcher then; without it, updates still work but players download more.

## Credentials

Publishing to a bucket needs its access key and secret. `chunkferry` never writes them into the workspace. It looks
for them in this order:

1. **Environment variables**: `CHUNKFERRY_S3_ACCESS_KEY` and `CHUNKFERRY_S3_SECRET_KEY` (and optionally
   `CHUNKFERRY_S3_SESSION_TOKEN` for [temporary AWS credentials](hosting-aws-s3-cloudfront.md#temporary-credentials),
   and `CHUNKFERRY_S3_REGION`, used only when the publish profile has no region). When any of them is set, the
   environment is used alone. Use this in CI, and on Linux and macOS.
2. **The credential store**, written only when you answer yes to `Save the credentials to <store>? [Y/n]` after
   `publish` (or `republish`) asked for them in a terminal:
   - Windows: `%USERPROFILE%\.chunkferry\credentials.protected`, encrypted with DPAPI so only your Windows user on this
     machine can read it.
   - Linux and macOS: `$XDG_CONFIG_HOME/chunkferry/credentials.json` (default `~/.config/chunkferry/credentials.json`).
     It is **not encrypted**: it is created with mode `0600` in a `0700` folder, and the CLI warns when you save it
     (`credentials.warning`). Prefer the environment variables.

They are only keys. The endpoint, bucket, prefix and public URL always come from the channel's publish profile in
`chunkferry.workspace.json`, which `init --endpoint ...` writes.

The Cloudflare cache-purge token comes from `CLOUDFLARE_API_TOKEN`, else from the stored file; a token already in the
stored file is kept when `publish` saves new S3 credentials. To delete stored credentials:

```bash
chunkferry init --clear-credentials
```

It warns when `CHUNKFERRY_S3_*` variables are still set, because those keep supplying credentials.

## Publishing the next version

Change your game files, then build and publish a new version from inside the workspace folder. `build` reads the
source folder you gave quickstart, chunks it and compares it with the previous version; `publish` uploads the new
objects and switches `channel.json` last, so players never see a half-uploaded version.

```
C:\work\shard> chunkferry build --version 1.0.1
build: complete 1701014/1701014
Built prod/1.0.1 (staged) in 0.1s
  Files:          3
  Managed:        exact (the listed files)
  Total size:     1.6 MB
  Unique chunks:  24
  After dedup:    1.6 MB
  Stored (zstd):  1.6 MB in 1 bundle(s)
  Signature:      signed (7cc2b317bbb68b54)
Delete entries computed against prod/1.0.0.
Next: chunkferry publish --channel prod --version 1.0.1

C:\work\shard> chunkferry publish --target dir:../cdn
Published prod/1.0.1: 6 uploaded (1.6 MB), 0 already there.
Signed by: 7cc2b317bbb68b54
Update packs: 1 (newest earlier version first: 363 B)
Manifest:     C:\work\cdn\prod\versions\1.0.1\manifest.json.zst
channel.json: C:\work\cdn\prod\channel.json
Players now receive this version.
```

An update pack is a small difference for players on an earlier version; see [update packs](cli-reference.md#update-packs).

Without a bucket, add `--target dir:../cdn` to every `publish` and `republish`; without it they stop with
`publish.profileMissing` or `republish.profileMissing` (exit 3). With a bucket configured, neither needs `--target`.

Each channel has a version pattern in `chunkferry.workspace.json` (`versionPattern`); by default `prod` takes `1.2.3`,
`beta` takes `1.2.3-beta.1` and `dev` takes any name. `build` and `republish` check the name of the new version against
it. `promote` and `publish` take a built version as it is, so a promoted version keeps its name in the target channel
unless you rename it with `--as` (the example below promotes `1.0.1` to `beta` unchanged).

A player's next patch downloads only what changed (here a few bytes in one large file, and a small text file):

```
C:\work> chunkferry scan --url ./cdn/prod --install ./install --trusted-key shard/chunkferry-signing.key.pub.pem
Signature verified against trusted key(s) 7cc2b317bbb68b54
Scan against 1.0.1:
  Up to date:  1
  To update:   2
  To delete:   0
Update required: download about 76 B in 2 request(s), reuse 1.4 MB locally, resume 0 B, needs 1.4 MB free (812.80 GB available).
Free space required, including the 64.0 MB margin: 65.4 MB.
Estimates assume no network faults, retries or multi-range fallback. Run 'chunkferry patch' to apply the update.

C:\work> chunkferry patch --url ./cdn/prod --install ./install --trusted-key shard/chunkferry-signing.key.pub.pem
Signature verified against trusted key(s) 7cc2b317bbb68b54
Patched to 1.0.1: 2 file(s) updated, 0 deleted.
Version:         1.0.1
Files updated:   2
Files deleted:   0
Downloaded:      76 B in 2 request(s)
Reused locally:  1.4 MB
Resumed:         0 B
Elapsed:         00:00:00
```

`chunkferry status` shows each channel's live version, and `status --versions` lists the built ones.

## Promote

**Promote** copies a built version into another channel as a staged version, for example to test on `beta` what you
will ship on `prod`, or the other way round. It is local only; `publish` then uploads it and signs it again:

```
C:\work\shard> chunkferry promote --version 1.0.1 --from prod --to beta
Promoted prod/1.0.1 -> beta/1.0.1 (staged).
Next: chunkferry publish --channel beta --version 1.0.1
```

(As above, add `--target dir:../cdn` to that `publish` if you have no bucket yet.)

Use `--as <version>` to give it another name in the target channel.

Files that earlier `beta` versions have and the promoted version does not are deleted on players' PCs, as with `build`.

## Go back to an earlier version

Versions only go forward: an install that updates from your channel refuses an older `channel.json` and any other version
picked by number. To take back a bad `1.0.1`, publish the files of `1.0.0` again as a new version:

```
C:\work\shard> chunkferry republish 1.0.0 --as 1.0.2 --target dir:../cdn
prod/1.0.2 has the files of 1.0.0 and replaces 1.0.1.
Published prod/1.0.2: 7 uploaded (1.6 MB), 0 already there.
Signed by: 7cc2b317bbb68b54
Update packs: 2 (newest earlier version first: 360 B, 75 B)
Manifest:     C:\work\cdn\prod\versions\1.0.2\manifest.json.zst
channel.json: C:\work\cdn\prod\channel.json
Players now receive this version.
```

In a terminal it first shows what it will do and asks. You do not need the old source folder. Players on `1.0.1` download
only what differs, and files that only `1.0.1` had are deleted. Bundles that are already in your bucket are copied there,
not uploaded again. If it is interrupted, finish it with `chunkferry publish --version 1.0.2`.

## CI and scripts

Every command takes `--json`: it writes exactly one JSON object to stdout (`command`, `ok`, `exitCode`, `data`,
`error`, `warnings`) and never prompts. The process exit code equals `exitCode`, so scripts can branch on it; the
codes and their meanings are in the [exit-code table](cli-reference.md#exit-codes), and each one is explained in
[troubleshooting](troubleshooting.md). `--json`, `--non-interactive`, redirected input/output and `CI=true` all turn
prompts off; a missing input is then exit 2 or 3 instead of a question.

**Keep the workspace's `channels/` folder between CI runs**, for example on a disk that stays or in storage that each run
restores and saves again. Without it, a release has no delete entries for files you removed: players who update from the
channel still lose them, installs by version number keep them. `publish` then warns with
`publish.unknownLiveVersion`. What needs which part:

| Under `channels/<channel>/` | Needed for |
|---|---|
| `channel.json` | The live version, the publish history and the last `sequence`. `republish` and update packs use the history. |
| `versions/<last built version>/`: `manifest.json.zst` and `version.json` | `build`: which files were deleted since. After a `promote`, also the version before the promoted one. |
| `versions/<version>/`, complete, for the last three published versions | `publish`: the update packs. Without them players download more. |

`chunkferry versions cleanup` removes older version folders. Back up any versions it keeps with the
`versions.noManifestDigest` warning. Those releases need their original local folders for `republish`.
The `.chunkferry/` folder of the workspace may be lost.

**Run only one job per channel at a time**, from `build` to the end of `publish`, and the same for `promote` and
`republish`. The version lock works only inside one workspace folder: two build servers that publish at the same time
can both write the same `sequence`, and the last one wins. On GitHub Actions, put this in the workflow (or the job):

```yaml
concurrency:
  group: chunkferry-prod        # one group per channel; the same name in every workflow that publishes to it
  cancel-in-progress: false     # let a running publish finish
```

If the jobs share one `channels/` folder, use one group for the whole workspace.

In CI, pass the bucket credentials and the signing key as secrets through the environment. The signing key variable
holds the PEM **text** of a portable key (`chunkferry key import <backup> --out ci.key --plaintext`), and it is used only when the workspace has
no `signing.keyPath`, so remove `keyPath` from the CI copy of `chunkferry.workspace.json` (or pass `--key <file>`).
Run this in the workspace folder, with your game files in `game` inside it (or change `--source`). It publishes to the
bucket in `chunkferry.workspace.json`:

```bash
export CHUNKFERRY_S3_ACCESS_KEY=...  CHUNKFERRY_S3_SECRET_KEY=...   # from CI secrets
export CHUNKFERRY_SIGNING_KEY="$SIGNING_KEY_PEM"                    # from a CI secret
chunkferry build --version "$VERSION" --source ./game --json > build.json
chunkferry publish --version "$VERSION" --json > publish.json
```

A player-side check in a script: `chunkferry scan --url <channel-url> --install <folder> --trusted-key <pub.pem>
--fail-if-outdated` exits 7 when an update is pending.

Next: [hosting guides](README.md#hosting), [signing and keys](signing-and-keys.md),
[troubleshooting](troubleshooting.md), [CLI reference](cli-reference.md).
