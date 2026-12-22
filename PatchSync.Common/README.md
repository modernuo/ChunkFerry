# PatchSync.Common

Shared building blocks of PatchSync, a CDN-only delta patcher for game client files: FastCDC content-defined chunking, the release manifest and chunk-table/bundle wire formats, hashing and storage abstractions. Most applications reference `PatchSync.SDK` instead; this package comes along as its dependency.

## Install

```
dotnet add package PatchSync.Common
```

## Usage

Reference it directly only to read or write PatchSync release artifacts:

```csharp
using PatchSync.Common;
// Chunk, hash and parse release data with the types in this assembly.
```

See the [PatchSync documentation](https://github.com/modernuo/PatchSync/tree/main/docs) for the release layout, CLI and hosting guides.
