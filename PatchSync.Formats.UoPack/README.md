# PatchSync.Formats.UoPack

PatchSync format plugin for ModernUO client packs (pack-format 1.x): each Kind 3 zstd frame and each compressed record-store record is one delta unit; raw records are chunked content-defined.

## Install

```
dotnet add package PatchSync.Formats.UoPack
```

## Usage

Add the plugin to the SDK `FormatRegistry` so releases that contain ModernUO packs patch record by record:

```csharp
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Formats;
var formats = FormatRegistry.Empty.Add(new UoPackFormat());
```

See the [PatchSync documentation](https://github.com/modernuo/PatchSync/tree/main/docs) for the release layout, CLI and hosting guides.
