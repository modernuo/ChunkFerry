# Signing and keys

ChunkFerry releases are served from a plain CDN, so anyone who controls the bucket, the CDN, or the network path
could otherwise change what clients install. Signing closes that gap: the publisher signs `manifest.json.zst` and
`channel.json` with a private key that never leaves the publishing machine, and clients refuse any release that is
not signed by a key they were built to trust.

- Algorithm: ECDSA P-256 with SHA-256 (`ecdsa-p256-sha256`), using .NET's built-in crypto only. The `.sig` format
  carries an algorithm id, so another algorithm can be added later without breaking existing signatures.
- A signature covers the exact bytes of the file as uploaded. There is no canonicalization, so any byte change,
  including whitespace, invalidates it.
- Signatures live beside the file they sign: `versions/{version}/manifest.json.zst.sig` and `channel.json.sig`.
- `chunks.bin.zst` and the bundles are not signed separately. The manifest pins the size and SHA-256 of `chunks.bin.zst`,
  `chunks.bin.zst` pins every chunk, and every file is hashed before it is committed, so one verified manifest covers
  the whole release.

## The `.sig` file

A `.sig` file is a JSON array of up to 8 entries:

```json
[
  { "alg": "ecdsa-p256-sha256", "keyId": "3f9a0c1d2e4b5a67", "sig": "<base64 of the 64-byte r||s signature>" }
]
```

`keyId` is the first 16 lowercase hex characters of the SHA-256 of the public key (SubjectPublicKeyInfo DER). It is
an array so that signatures from two keys can sit side by side during key rotation. A client accepts the file when
at least one entry from a key it trusts verifies. Entries with unknown algorithms or untrusted key ids are ignored.

## 1. Generate a key pair

```bash
chunkferry keygen                       # ./chunkferry-signing.key and ./chunkferry-signing.key.pub.pem
chunkferry keygen --out keys/release-a.key
chunkferry keygen --out ci.key --plaintext
```

`keygen` prints the key id and the two paths. It never overwrites an existing key file unless you pass `--force`,
because a lost private key cannot be recovered. Real output (Windows, paths shortened):

```
$ chunkferry keygen --out other.key
keyId:       d83b8dda0f9cd3ac
private key: C:\shard\other.key (DPAPI-protected, this Windows user only)
public key:  C:\shard\other.key.pub.pem
Never commit or upload the private key. Give clients the public key.
```

The **key id** is how every message and every `.sig` entry names a key (see [the `.sig` file](#the-sig-file)). It is
derived from the public key, so the same key always has the same id, and you can tell which key signed a release
without opening any file.

`init --quickstart` runs `keygen` for you and writes `chunkferry-signing.key` and `chunkferry-signing.key.pub.pem` into
the workspace folder (the workspace's `.gitignore` excludes `*.key` and `*.keybackup`). The workspace records them as
`signing.keyPath` and `signing.trustedKeyPaths`.

- **Private key** (`<path>`): on Windows it is protected with DPAPI by default, so only the same Windows user on
  the same machine can read it. Use `--plaintext` to get a portable PKCS#8 PEM, for example for CI or another
  machine. On Linux and macOS the file is always a PEM created with mode `0600`.
- **Public key** (`<path>.pub.pem`): a `PUBLIC KEY` PEM. This is what you ship to clients. It is not secret.

Keep private keys out of source control. On Windows a new file inherits the access rules of its folder, so keep
the key in your user profile (for example `%USERPROFILE%\.chunkferry\`) rather than in a shared or synced folder. If
you move the key, update `signing.keyPath` in `chunkferry.workspace.json`.

### Back up the private key

Every launcher you ship trusts a fixed list of public keys. If you lose the private key, you cannot publish an update
those launchers accept: you have to ship new launchers that trust a new key, and players must install them by hand.
**Back the key up before you ship a launcher.** The CLI reminds you with warning `signing.keyBackup`.

```bash
chunkferry key export --out E:/release.keybackup          # asks for a password; run it in the workspace
chunkferry key import E:/release.keybackup                # on the new PC, in the workspace
```

- **Copying the key file is not a backup on Windows.** Only the same Windows user on the same machine can read a
  DPAPI-protected key. `key export` writes a password-protected file that works on any PC.
- **Keep two copies in different places,** and the password somewhere else, such as a password manager. Never put a
  backup in the bucket, the game folder, source control or a chat. Whoever has the file can try passwords without
  limit, so use a long one (at least 12 characters; several random words work well).
- **Moving the workspace to a new PC:** copy it, then run `key import` with `--force`, because the copied key file is there
  but unreadable. A key is only ever replaced by itself: `key import` refuses if the `.pub.pem` is a different key.

### Keep a spare key

A spare key lets you keep publishing after you lose the main key, without a launcher update:

1. Create it with `chunkferry keygen --out spare.key`, export it with `chunkferry key export --key spare.key --out ...`,
   and delete `spare.key`. Keep `spare.key.pub.pem`.
2. Trust both public keys in the first launcher you ship, and list both `.pub.pem` files in `trustedKeyPaths`.
3. If you lose the main key, run `chunkferry key import <backup> --out spare.key` and set `signing.keyPath` to
   `spare.key`.

A spare helps with a **lost** key. A **stolen** key keeps working until players have a launcher that no longer trusts it, so
[rotate](#5-key-rotation) at once.

### Why the private key is never uploaded

The bucket and the CDN are exactly what signing protects against: anyone who can change files there could also take
a private key stored there and sign whatever they want. `publish` uploads only the release objects (`bundles/`,
`chunks.bin.zst`, `manifest.json.zst`, the `.sig` files and `channel.json`); the workspace, its keys and `.chunkferry/` state are
never uploaded. Clients only ever need the public key, which you ship inside the launcher.

### CI: the `CHUNKFERRY_SIGNING_KEY` environment variable

In CI, store the private key as a secret and expose it as `CHUNKFERRY_SIGNING_KEY`. The variable holds the PEM
**text** of the private key, not a file path. Make that PEM from your backup with
`chunkferry key import <backup> --out ci.key --plaintext`, and delete `ci.key` once the secret is stored. Every command that signs
reads it when no key file is configured.

## 2. Sign

### Automatically on build and publish

`chunkferry build` and `chunkferry publish` sign whenever a signing key is available:

- With a `signing` section in `chunkferry.workspace.json`, its keys are used and a missing key is an error.
- Without one, `CHUNKFERRY_SIGNING_KEY` is used when it is set. Otherwise the release is unsigned and the commands
  say so.

```json
{
  "signing": {
    "keyPath": "C:/Users/me/.chunkferry/release-a.key",
    "additionalKeyPaths": [],
    "trustedKeyPaths": ["keys/release-a.key.pub.pem"]
  }
}
```

| Field | Meaning |
| --- | --- |
| `keyPath` | Private key file. Relative paths are resolved against the workspace root. Omit it to use `CHUNKFERRY_SIGNING_KEY`. |
| `additionalKeyPaths` | More private key files. Each adds its own entry to the `.sig` (key rotation). |
| `trustedKeyPaths` | Public key files (one `PUBLIC KEY` PEM each) your clients trust. When set, a build or publish where none of the signing keys is among them fails before anything is built or uploaded, so a wrong key never reaches clients. When empty, the signing keys' own public halves are used. |

The workspace file only names paths. Private key material never goes into it.

`publish` always signs the exact `manifest.json.zst` bytes it is about to upload, and signs `channel.json` when it
rewrites it. It writes a fresh `manifest.json.zst.sig` with one entry per workspace key (`keyPath` plus
`additionalKeyPaths`), replacing whatever `.sig` was there, including entries added by hand with `sign --add`. A
leftover `.sig` (for example after `promote` rewrote a manifest) is never uploaded as-is, and an unsigned publish
uploads no `.sig` at all. `publish` prints the key ids that signed, or an "Unsigned release" warning. The TUI
shows the same line in its status bar, and its final line says `Publish completed — signed by <key ids>` or
`Publish completed — UNSIGNED release`.

### By hand: `chunkferry sign`

```bash
chunkferry sign path/to/versions/1.2.0/manifest.json.zst --key release-a.key
chunkferry sign path/to/output-dir --key release-a.key            # every manifest.json.zst and channel.json under it
chunkferry sign path/to/manifest.json.zst --key a.key --key b.key     # two signatures in one .sig
chunkferry sign path/to/manifest.json.zst --key b.key --add           # keep existing entries, add b's
```

`--key` may be repeated. Without `--key`, `CHUNKFERRY_SIGNING_KEY` is used. `--add` keeps the entries already in the
`.sig` and adds or replaces the given keys' entries. Without `--add` the `.sig` is rewritten.

`sign` is for release trees you host and upload yourself. It does not feed `publish`: `publish` re-signs with the
workspace keys and replaces any `.sig` that `sign` wrote. To sign published releases with more than one key, use
`additionalKeyPaths` (see [Key rotation](#5-key-rotation)).

## 3. Upload order

`publish` uploads in this order, and you should use the same order if you upload by hand:

1. bundles, `chunks.bin.zst`
2. `versions/{version}/manifest.json.zst`
3. `versions/{version}/manifest.json.zst.sig`
4. `channel.json.sig`
5. `channel.json` (always last)

`channel.json` and every `.sig` are uploaded with `Cache-Control: no-cache`, so a re-signed release reaches clients
right away. Release content is immutable and cached for a year.

`channel.json.sig` holds the signatures of the new `channel.json` and those of the one it replaces. If a publish
stops between steps 4 and 5, clients therefore still accept the old `channel.json`. The next publish drops the
older signatures. Only signatures that verify with the workspace's keys are kept, up to the limit of 8 in one file.

The file and its `.sig` are separate objects, so for a moment a client can see a new file with an old signature
or the other way round. The CLI handles this: when a signature check on `channel.json` or `manifest.json.zst` fails, it
fetches both once more before it reports the failure. Launchers built on the SDK should do the same.

## 4. Verify on the client

### CLI

`patch`, `repair`, `scan` and `verify` take:

| Flag | Effect |
| --- | --- |
| `--trusted-key <file>` | A public key file (one `PUBLIC KEY` PEM block, or DER) trusted to sign releases. Repeat it to trust several keys; a file holding more than one key is refused. Required: without it (and without `--allow-unsigned`) the command fails with `trust.keyRequired`, exit 3, before any request. |
| `--allow-unsigned` | Turns signature checking off, even when `--trusted-key` is given. It prints a warning (`trust.unverified`). Development only. |
| `--channel-id <id>` | Refuses a `channel.json` that names another channel (`channel.mismatch`, exit 4). |

```bash
chunkferry patch --url https://cdn.example.com/prod/ --install C:/Games/MyShard --trusted-key release-a.key.pub.pem --channel-id prod
```

With a trusted key, `channel.json` is checked against `channel.json.sig` before it is read, and `manifest.json.zst`
against `manifest.json.zst.sig` before it is parsed. With `--version`, `channel.json` is not read at all (and so not
verified); only `manifest.json.zst` and its `.sig` are checked. An install that follows a channel refuses `--version`,
except for the version it has (`channel.versionRefused`). On success the command prints
`Signature verified against trusted key(s) <key ids>`. On failure it names the file whose check failed, fetches once
more, and if it still fails nothing in the install is touched and the command exits with code 4
(`VerificationFailed`) and one of these messages:

| Failure | Message |
| --- | --- |
| `.sig` missing | The release is not signed (`<file>.sig` missing). |
| Signature does not match | The signature on `<file>` is invalid: the release may have been tampered with, or was changed without being re-signed. |
| Signed only by other keys | `<file>` is signed by an untrusted key (the message lists the key ids found). |
| `.sig` unreadable | The signature file `<file>.sig` is not valid. |

What a rejected signature looks like (real output; `other.key.pub.pem` is a key that did not sign the release):

```
$ chunkferry patch --url ./cdn/prod --install ./install --trusted-key other.key.pub.pem
warning: Signature check of channel.json failed (NoTrustedSignature); fetching again in case a publish is in progress...
error: channel.json is signed by an untrusted key: None of the 1 signature(s) is from a trusted key (signed by key id b94d30723df84214).
hint: Check --trusted-key. Nothing was changed.
$ echo $?
4
```

and for a `channel.json` that was edited after it was signed:

```
error: The signature on channel.json is invalid: the release may have been tampered with, or was changed without being re-signed.
hint: Nothing was changed.
```

With `--json` the same failures are `release.untrustedSigner`, `release.signatureInvalid`, `release.unsigned` and
`release.signatureMalformed` (see the [error codes](cli-reference.md#errors)). [Troubleshooting](troubleshooting.md#signature-rejected)
says what to do about each.

With `--allow-unsigned`, the commands print a one-line warning that the release is not verified. The TUI's player
tools take the same two choices: trusted key files, or the explicit "allow unsigned releases" switch.

### SDK

Trust is configuration. The SDK never downloads keys from the CDN, because then whoever controls the CDN would
choose the keys. Ship the public key with your launcher (embedded resource, config file, or constant).

```csharp
var options = new PatchClientOptions
{
    // One entry per trusted key; during a key rotation, ship both the old and the new key.
    TrustedKeys = PatchClientOptions.ParseTrustedKeys([ReleaseKeyA, ReleaseKeyB]),
    // The default, shown for clarity: with an empty key list the constructor throws instead of patching unverified.
    RequireSignature = true,
    // Refuse another channel's channel.json served at this URL.
    ExpectedChannelId = "prod",
};
using var client = new ChunkFerryClient(storage, options); // storage rooted at the channel URL

// Reads channel.json (checked against channel.json.sig), then loads the current release: with an update
// pack, rebuilt from the installed one and checked against the SHA-256 in channel.json; else manifest.json.zst, checked against
// its .sig and the SHA-256 in channel.json. PatchAsync refuses a replayed older channel.json.
var release = await client.GetUpdateAsync(installDir, ct);
await client.PatchAsync(installRoot, release, progress, ct);
```

The [SDK integration guide](sdk-integration.md) has the complete launcher flow, error handling and the rest of the
client API.

- `PatchClientOptions.ParseTrustedKeys` takes one key per string, as a PEM block or the base64 of the
  SubjectPublicKeyInfo DER, which is convenient for keys stored as strings. `TrustedKey.FromPem` reads a `.pub.pem`
  file and refuses text with more than one `PUBLIC KEY` block.
- `RequireSignature` defaults to `true`: with no keys the `ChunkFerryClient` constructor throws, so a launcher whose
  key configuration is missing cannot silently accept unsigned releases. `false` is the explicit opt-out that turns
  verification off, even when keys are configured; use it only in development (unsigned local builds).
- Failures throw `ManifestSignatureException` (a `ManifestVerificationException`) with `Reason` = `Missing`,
  `Malformed`, `NoTrustedSignature` or `Invalid`, and `SignedPath` naming the file. Another channel's
  `channel.json` throws `ChannelMismatchException`, a replayed older one `StaleChannelException`, and one below
  `MinimumChannelSequence` `ChannelBelowMinimumException` (all `ManifestVerificationException`s).
- Trust is established in two places only: `GetReleaseAsync` (through the `IManifestVerifier` hook, before the
  manifest is parsed and before `chunks.bin.zst` is requested) and `GetVerifiedChannelBytesAsync`.
  `GetChannelAsync` and `GetCurrentReleaseAsync` build on these two. Read `channel.json` only through
  `GetChannelAsync` (or `GetVerifiedChannelBytesAsync` for its raw bytes). The channel check uses
  `TrustedKeys` only (a custom `ManifestVerifier` is not used for it); when signatures are not required the bytes are
  returned unverified.
- When a signature is required, `PatchAsync`, `ScanAsync`, `VerifyAsync` and `RepairAsync` refuse a
  `LoadedRelease` that was built by hand or loaded with a verifier that does not authenticate.
  `GetChannelReleaseAsync` and `GetChannelUpdateAsync` refuse a `ChannelInfo` read by a client that did not check
  signatures, or that trusts a key this client does not.
- A custom launcher can supply its own `IManifestVerifier` through `PatchClientOptions.ManifestVerifier`. When
  signatures are required it must implement `IAuthenticatingManifestVerifier`, or its releases are refused. An
  `IAuthenticatingManifestVerifier` must throw unless it cryptographically verified the manifest bytes: returning
  normally marks the release authenticated.
- The envelope primitives live in `ChunkFerry.Common.Signing`: `SignatureEnvelopeVerifier` checks a `.sig` against
  content and trusted keys, `EnvelopeSigner` produces entries with a `SigningKey`. Both serve `manifest.json.zst` and
  `channel.json`.

## 5. Key rotation

Clients trust a fixed list of keys, so rotation goes through a period where both keys are trusted:

1. Generate key B: `chunkferry keygen --out release-b.key`.
2. Ship launcher builds that trust both A and B.
3. Publish with both keys, so every `.sig` carries an entry from A and one from B. Old launchers that trust only A
   still verify through A's entry, and new launchers verify through either. The two signatures are independent: A does not vouch
   for B, a launcher trusts B only because you built B's public key into it.
   - **With `publish`:** keep A as `keyPath`, add B to `additionalKeyPaths`, and add B's public key to
     `trustedKeyPaths` if you list trusted keys. Every publish from then on signs `manifest.json.zst` and `channel.json`
     with both keys. Do not use `sign --add` for published releases: `publish` re-signs with the workspace keys and
     drops entries it did not make.
   - **Hand-hosted trees** (you upload the files yourself): `chunkferry sign <dir> --key A --key B`, or
     `chunkferry sign <dir> --key B --add` to append B to the existing envelopes, then upload the `.sig` files.
4. When the old launchers are gone, sign with B only: set `keyPath` to B, remove it from `additionalKeyPaths`, and
   remove A from `trustedKeyPaths` (by hand: `chunkferry sign <dir> --key B`).

If a private key leaks, start this procedure at once and ship launchers that no longer trust the leaked key. Until
those launchers are installed, anyone with the leaked key can sign releases that old launchers accept.

## 6. Protect the launcher

Signing protects game files only as well as the launcher that checks them. Whoever can replace the launcher can
replace the trusted key inside it, so the launcher needs its own protection.

### The public key is part of the launcher

Compile the public key into the launcher. Never download it: whoever controls the bucket would then choose the key.
You do not need to publish it either. Every signature names its key id, so a launcher that sees an unknown id knows a
newer launcher may exist. That is only a hint to look for a launcher update, never a reason to trust the new key.

### Launcher updates

The launcher must check each update of itself before running it, with something the bucket cannot change:

| Check | What it needs | Notes |
|---|---|---|
| **Code-signing certificate** | A certificate from a CA. | Check before running that the signature is valid **and that the signer is you**; any valid signature is not enough. It also helps with the first download: Windows can show your name as the publisher. |
| **Separate launcher key** (free) | A second ChunkFerry key pair, never used for the game. | The public half is compiled into the launcher. The private half stays offline and is used only to release a launcher. |

With either check, launcher updates can be hosted anywhere, even in the game bucket. Do not reuse the game key for the
launcher: it is used at every publish, often in CI, and one stolen key would then give away both.

**Signing the program is not enough if nothing checks the signature.** An updater that compares a download only
with a checksum from the same server accepts whatever that server offers. Find out what your
updater checks. If it is only a checksum, add your own check before
applying the update, or keep the feed on a separate account.

[Updating the launcher itself](sdk-integration.md#updating-the-launcher-itself) shows a launcher that updates from its own
ChunkFerry channel.

### The first download

Nothing built into a launcher can protect the first download, because the player has no launcher yet.

- **Host the installer away from the game bucket,** on a separate account with two-factor sign-in, such as GitHub
  Releases. Do this even with a certificate.
- **Protect the page that links to it** equally well: changing the link is as good as changing the file.
- **Limit the bucket credentials** used to publish game files to that bucket.
- A checksum on another site helps the few players who compare it.

### When an update is refused

Players whose launcher stops working download it again, and that is an unprotected first download. So someone who
controls the bucket could break updates on purpose and offer "a fixed launcher". Do not help them:

- **Keep the installed game playable.** A refused update changes nothing in the install, so say that the update is
  unavailable and still offer Play.
- **Send players only to an address compiled into the launcher,** never to one read from the bucket.

At every start, the launcher should:

1. Look for a launcher update, check it, and restart into it.
2. Look for a game update, checked with the built-in game keys.
3. If either is refused or unavailable, say so and still offer Play when a complete version is installed.

Look for a launcher update at every start, not only when a signature fails: releases signed with a stolen key look
valid, and only a new launcher stops trusting it. An expired or replaced key never needs a new download of the game.

## Threat model

Signing protects against:

- A compromised CDN, bucket or storage account serving modified files or a different release. `channel.json` also
  names the SHA-256 of its current `manifest.json.zst`, so another signed manifest at that version is refused.
- Tampering in transit (for example a proxy or a plain-HTTP mirror).
- A release published with the wrong key, when the workspace lists `trustedKeyPaths`.

Signing does not protect against:

- **Replay to a fresh install.** Every `channel.json` carries a `sequence` that each publish raises,
  and an install records the highest one it was updated from. Patch and repair refuse a lower sequence of the same
  channel (`StaleChannelException`, CLI `channel.replayed`) and a release picked by version number
  (`InstallFollowsChannelException`, CLI `channel.versionRefused`) before touching a file, so replaying an old signed
  `channel.json` cannot downgrade an installed client. A new install has no record yet: an attacker who controls the CDN
  can still serve it an older, genuinely signed `channel.json`, and it installs that release. Set
  [`MinimumChannelSequence`](sdk-integration.md#installs-only-go-forward) in your launcher to refuse files older than the
  one you choose; anything from that one on is still accepted.
- **A player who wants an old version.** Players control their own PC: they can delete `.chunkferry/state.json`, switch
  channels or copy old files. Game servers must check the client version themselves.
- **Channel substitution without `ExpectedChannelId`.** `channel.json` names its channel, and a launcher that sets
  `ExpectedChannelId` (CLI `--channel-id`) refuses another channel's file (`ChannelMismatchException`, CLI
  `channel.mismatch`). A launcher that does not set it accepts any channel signed with a trusted key: the signed
  `prod` `channel.json` (and its releases) served at the `beta` URL is accepted. Set it, or use a separate key per
  channel.
- **Withholding updates.** The attacker can serve nothing, or keep serving the current release.
- **A stolen private key.** Protect the key (DPAPI, CI secrets) and rotate if it leaks.
- **A compromised launcher or client machine.** Whoever can replace the launcher can replace the trusted keys. See
  [Protect the launcher](#6-protect-the-launcher), which also covers the first download.

`--allow-unsigned` and `RequireSignature = false` turn all of this off. Use them only in development.
