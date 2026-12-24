# ChunkFerry.Formats.UoPack

ChunkFerry format plugin for ModernUO client packs (pack-format 1.x): each Kind 3 zstd frame and each compressed record-store record is one delta unit; raw records are chunked content-defined.

## Install

```
dotnet add package ChunkFerry.Formats.UoPack
```

## Usage

Add the plugin to the SDK `FormatRegistry` so releases that contain ModernUO packs patch record by record:

```csharp
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Formats;
var formats = FormatRegistry.Empty.Add(new UoPackFormat());
```

See the [ChunkFerry documentation](https://github.com/modernuo/ChunkFerry/tree/main/docs) for the release layout, CLI and hosting guides.
