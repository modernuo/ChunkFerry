# MinimalLauncher

The patch step of a shard launcher, in one file ([Program.cs](Program.cs)). It shows the whole client flow of the
ChunkFerry SDK:

1. Open the channel: `HttpStorageProvider` for an http(s) URL (pass `--multi-range` only for a host known to answer
   multi-range requests with `multipart/byteranges`; the default, one range per request, works everywhere), or
   `LocalStorageProvider` for a local folder or `file://` URI.
2. Trust your public key (`PatchClientOptions.ParseTrustedKeys`) and register the UO format plugins (`uop-v1`,
   `uopack-v1`). `RequireSignature = true` refuses unsigned or tampered releases, and fails closed when no key is set.
3. `GetUpdateAsync` reads `channel.json` (its signature is checked), then loads and verifies the release it
   names as current.
4. `PatchAsync` the install folder, printing progress.

Ctrl+C cancels the update; a second Ctrl+C ends the process at once. A cancel before the commit starts leaves the
install as it was, and the next run reuses the data already downloaded (up to the last checkpoint, which the engine
also takes when it is cancelled). Once the commit has started it is completed, by this run or the next.

When an update fails or is refused, the sample still says which installed version can be played (unless a crash left an
update half-applied, or another update is running), and names only the download page compiled into it
(`OfficialDownloadPage`; set it to your own). [Protect the launcher](../../docs/signing-and-keys.md#6-protect-the-launcher)
explains why.

[LauncherUpdate.cs](LauncherUpdate.cs) updates the launcher itself from its own channel, signed with a separate key. The
sample program does not call it; copy it into yours if you do not use an installer tool. See
[Updating the launcher itself](../../docs/sdk-integration.md#updating-the-launcher-itself).

The region between `// docs:begin patch-flow` and `// docs:end patch-flow` is the part a launcher copies; the SDK
guide includes it from here. It is one method (`UpdateAsync`, whose parameters are its inputs) plus its progress
printer, and compiles on its own; a test checks that.

The channel URL is the channel root: `channel.json` and `versions/` sit directly under it (for example
`https://patch.example.com/prod/`, not the bucket root).

## Run it against the quickstart output

Publish a first version to a local folder with the CLI (see the [quickstart](../../docs/quickstart.md)):

```
C:\work> chunkferry init shard --quickstart --source ./game --target dir:./cdn
  Channel URL: file:///C:/work/cdn/prod
  Public key:  MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...
```

Then patch an empty folder with the sample, passing the channel URL and the public key quickstart printed:

```
dotnet run --project samples/MinimalLauncher -- file:///C:/work/cdn/prod C:/work/install MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE... --channel-id prod
```

A second run prints `Already up to date (1.0.0).` For a real CDN pass the public channel URL instead, for example
`https://patch.example.com/prod/`.

Usage: `MinimalLauncher <channelUrlOrPath> <installDir> <publicKeyBase64> [--channel-id <id>] [--multi-range]`.
`--channel-id` sets `ExpectedChannelId`, so another channel's `channel.json` served at the URL is refused; a real
launcher hard-codes it next to its public key.

## Exit codes

The same codes as the `chunkferry` CLI (see [cli-reference](../../docs/cli-reference.md)), so scripts treat both alike:

| Code | Meaning |
|---|---|
| 0 | Patched, or already up to date. |
| 1 | Failed: the channel or release is not found (404), another launcher or the CLI holds the install lock, files are in use, the disk is full, and so on. |
| 2 | Wrong arguments. |
| 3 | No valid trusted key: the public key is not a valid key, or the key list is empty (`RequireSignature = true` fails closed). |
| 4 | Update rejected: a signature is missing, untrusted or invalid, the release or `channel.json` is invalid, `channel.json` is for another channel or older than the one the install already used, or downloaded data does not match the signed release. |
| 5 | Download failed after retries (network error, timeout, a host that breaks range requests). Run again to resume. |
| 130 | Cancelled (Ctrl+C). Run again to resume. |

One difference from the CLI: a `403` on `channel.json` is exit 5 here (the sample cannot tell which file failed),
where the CLI reports it as "no channel.json" (exit 1).

## In your own launcher

The sample references the projects in this repository. In your launcher reference the packages instead:

```xml
<PackageReference Include="ChunkFerry.SDK" Version="1.0.0" />
<!-- Only for Ultima Online files; for another game, leave these out, and the Formats line in the code. -->
<PackageReference Include="ChunkFerry.Formats.Uop" Version="1.0.0" />
<PackageReference Include="ChunkFerry.Formats.UoPack" Version="1.0.0" />
```
