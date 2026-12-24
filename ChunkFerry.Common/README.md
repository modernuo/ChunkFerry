# ChunkFerry.Common

Shared building blocks of ChunkFerry, a CDN-only delta patcher for game client files: FastCDC content-defined chunking, the release manifest and chunk-table/bundle wire formats, hashing and storage abstractions. Most applications reference `ChunkFerry.SDK` instead; this package comes along as its dependency.

## Install

```
dotnet add package ChunkFerry.Common
```

## Usage

Reference it directly only to read or write ChunkFerry release artifacts:

```csharp
using ChunkFerry.Common;
// Chunk, hash and parse release data with the types in this assembly.
```

See the [ChunkFerry documentation](https://github.com/modernuo/ChunkFerry/tree/main/docs) for the release layout, CLI and hosting guides.
