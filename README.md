<p align="center">
  <a href="https://chunkferry.dev">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset=".github/assets/ferry-dark.svg">
      <img src=".github/assets/ferry-light.svg" width="100%" alt="ChunkFerry: players download only what changed. A ferry carries three changed chunks from your CDN to a player's PC, which already has the rest.">
    </picture>
  </a>
</p>

<p align="center">
  <a href="docs/quickstart.md"><b>Quickstart</b></a> &nbsp;·&nbsp;
  <a href="docs/sdk-integration.md"><b>SDK guide</b></a> &nbsp;·&nbsp;
  <a href="docs/cli-reference.md"><b>CLI reference</b></a> &nbsp;·&nbsp;
  <a href="https://chunkferry.dev"><b>chunkferry.dev</b></a>
</p>

ChunkFerry updates game clients straight from a plain CDN or bucket. There is no patch server to run. It is a command-line tool
for publishing and a .NET SDK for launchers, and it works with any game's files, with extra support for Ultima Online.

- **Small updates.** Players download the parts of files that changed, not the whole files.
- **Signed.** Every release is signed with your key. A launcher refuses anything else, even from your own CDN.
- **Hard to break.** An interrupted update resumes, a crash never leaves a file half old and half new, and `repair` restores damaged files.
- **Always forward.** To take back a bad release, publish the old files again as a new version.

> [!NOTE]
> 1.0 is in final testing. Until it is released, [build it from source](#building-from-source).

## How small are updates?

<picture>
  <source media="(prefers-color-scheme: dark)" srcset=".github/assets/update-sizes-dark.svg">
  <img src=".github/assets/update-sizes-light.svg" width="100%" alt="Download size of one update. OpenRA: whole game zipped 73.2 MB, changed files zipped 35.6 MB, ChunkFerry 4.6 MB. Endless Sky: whole game zipped 354 MB, changed files zipped 6.4 MB, ChunkFerry 0.5 MB. YARG: whole game zipped 119 MB, changed files zipped 108 MB, ChunkFerry 32.0 MB.">
</picture>

Measured in December 2026 on real releases, counting every byte the server sent. How a game packs its files decides how small its updates get: `chunkferry analyze` shows
which files cost players most. [All results, including where it does not help](docs/game-updates.md)

## Publish a game

Try it on your own machine first. This creates a signing key, builds version 1.0.0 and publishes it to a local folder:

```bash
chunkferry init shard --quickstart --source ./game --target dir:./cdn
```

Install it as a player would:

```bash
chunkferry patch --url ./cdn/prod --install ./install \
  --trusted-key shard/chunkferry-signing.key.pub.pem
```

After changing the game, publish the next version. Run the same `patch` again and it downloads only the difference:

```bash
chunkferry build --workspace shard --source ./game --version 1.0.1
chunkferry publish --workspace shard --version 1.0.1 --target dir:./cdn
```

Then point it at your bucket: [Cloudflare R2](docs/hosting-cloudflare-r2.md), [AWS S3 + CloudFront](docs/hosting-aws-s3-cloudfront.md) or
[Bunny](docs/hosting-bunny.md).

## Update from your launcher

```csharp
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Storage;

const string InstallDir = @"C:\Games\MyGame";
var options = new PatchClientOptions
{
    // Your public key, shipped inside the launcher. Never download it.
    TrustedKeys = PatchClientOptions.ParseTrustedKeys(["MFkwEwYHKoZIzj0CAQYI..."]),
    ExpectedChannelId = "prod",
};
var cdn = new HttpStorageProvider(new Uri("https://patch.example.com/prod/"));
using var client = new ChunkFerryClient(cdn, options);

// The current release, with its signature checked.
var release = await client.GetUpdateAsync(InstallDir);
// Downloads what changed, then switches to the new files safely.
await client.PatchAsync(InstallDir, release);
```

The [SDK guide](docs/sdk-integration.md) adds progress, cancelling, repair and error messages. The
[MinimalLauncher sample](samples/MinimalLauncher/README.md) is a complete small launcher.

| Package | Purpose |
|---|---|
| `ChunkFerry.SDK` | The client engine: patch, scan, verify and repair an install. |
| `ChunkFerry.Formats.Uop`, `ChunkFerry.Formats.UoPack` | Smaller updates for Ultima Online `.uop` files and ModernUO client packs. |
| `ChunkFerry.Common` | Chunking, manifest, hashing and signing. The SDK brings it in. |

## Learn more

- [Prepare your assets](docs/preparing-assets.md) for a small first download, and [pack game files](docs/packaging-game-files.md) so updates stay small.
- [Signing and keys](docs/signing-and-keys.md), including what signing protects against and what it does not.
- [Troubleshooting](docs/troubleshooting.md) and [all documentation](docs/README.md).
- Report security issues privately, as described in [SECURITY.md](SECURITY.md).

## Building from source

You need the .NET SDK version named in [global.json](global.json).

```bash
dotnet build -v q -clp:ErrorsOnly
dotnet test --output minimal
dotnet run --project ChunkFerry.CLI -- --help
```

[docs/contributing/](docs/contributing/README.md) covers the design, architecture and testing. Pull requests target `main` and are
squash-merged. Licensed under the [Apache License 2.0](LICENSE).
