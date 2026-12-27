# ChunkFerry.SDK

The ChunkFerry client engine for launchers: verifies a signed release, plans range downloads from a CDN, stages and commits file changes crash-safely, and tracks install state. Includes local and HTTP storage providers. Contains no game-specific code; add a format package such as `ChunkFerry.Formats.Uop`.

## Install

```
dotnet add package ChunkFerry.SDK
```

## Usage

Ship the shard owner's public release key in the launcher, point a storage provider at the channel URL, then load
the channel's current release and patch the install folder to it:

```csharp
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Storage;

const string ReleaseKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE..."; // from `chunkferry keygen`; never download it
var options = new PatchClientOptions
{
    TrustedKeys = PatchClientOptions.ParseTrustedKeys([ReleaseKey]),
    RequireSignature = true, // the default: unsigned or tampered releases are refused, and no key throws
};
using var client = new ChunkFerryClient(new HttpStorageProvider(new Uri("https://patch.example.com/prod/")), options);
const string InstallDir = @"C:\Games\MyShard";
var release = await client.GetUpdateAsync(InstallDir); // the current release, signature-checked
await client.PatchAsync(InstallDir, release);          // downloads only what changed; crash-safe commit
```

For Ultima Online files, register the format plugins (`ChunkFerry.Formats.Uop`, `ChunkFerry.Formats.UoPack`) in `PatchClientOptions.Formats` so
unchanged `.uop` entries and pack records are reused. `ScanAsync`, `VerifyAsync` and `RepairAsync` take the same
release. Failures throw typed exceptions; the SDK integration guide maps each one to a launcher message.

See the [ChunkFerry documentation](https://github.com/modernuo/ChunkFerry/tree/main/docs) for the release layout, CLI and hosting guides.
