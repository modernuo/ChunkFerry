# Format plugins

A format plugin teaches ChunkFerry where the meaningful pieces of a container file are, so an unchanged piece is
copied from the player's local file instead of downloaded, even when the container around it was rewritten. 1.0
ships two: `uop-v1` (`ChunkFerry.Formats.Uop`, UO `.uop` containers) and `uopack-v1` (`ChunkFerry.Formats.UoPack`,
ModernUO client packs).

A plugin is needed only when the client must read a container by itself. If your own tool writes the file, let it tell the build
where the pieces start instead: see [boundaries](cli-reference.md#content-boundaries).

## Contract

`IFormatPlugin` (`ChunkFerry.SDK/Formats/IFormatPlugin.cs`) is an `IChunkListProvider` with head detection:

```csharp
public interface IFormatPlugin : IChunkListProvider
{
    string FormatId { get; }                                       // e.g. "uop-v1", frozen forever
    bool Detect(string relativePath, ReadOnlySpan<byte> head);     // head = first 64 bytes (FormatRegistry.HeadLength)
    IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options); // seekable stream at position 0
}
```

(`FormatId` and `GetChunks` come from `IChunkListProvider` in `ChunkFerry.SDK/Release`.) A plugin only cuts a file into chunks. Fetch,
staging, journal and commit are the plain engine's, so a plugin cannot break crash safety or containment.

Rules every plugin must follow:

- **Deterministic.** The builder and every client must cut a file identically, on any OS, for any stream read
  pattern. The tiling of a format id is frozen: any change needs a new id.
- **Stateless and thread-safe.** One instance handles many files in parallel.
- **Bounded.** Tables read from the file are untrusted: bound every count and offset by the file length before
  allocating.
- **Never throw for bad data.** A file the plugin cannot parse is cut by `UnitTiler.Opaque`, exactly as the default
  chunker would.
- **Depends only on the SDK and Common.** `ChunkFerry.Formats.UoPack` reads only what the published pack format
  documents and does not reference ClassicUO.

## Units and tiling

A plugin lists `FormatUnit(Offset, Length, Splittable)` ranges and passes them to `UnitTiler.Tile`
(`ChunkFerry.SDK/Formats/UnitTiler.cs`), which owns the frozen tiling rules:

- Bytes between units are FastCDC-chunked, each gap on its own.
- A unit up to 4 MiB (or up to `MaxSize` if splittable) is one chunk; a longer one is FastCDC-chunked inside its
  range.
- Runs of units shorter than `MinSize` are grouped with a content-defined cut, so a small edit moves at most one
  group boundary.
- A layout with too many short pieces (more than `4 × length / MinSize + 1`) is chunked whole as plain, so a
  fragmented file never does worse than plain.
- An unsorted, overlapping, empty or out-of-range unit list makes the file opaque.

A unit's identity is the SHA-256 of its **stored** bytes (the compressed frame as it sits in the file). Only a
stored-bytes match proves that copying it verbatim reproduces the published file.

## The two 1.0 plugins

| | `uop-v1` | `uopack-v1` |
|---|---|---|
| Detect | path ends in `.uop` and the head starts with `MYP\0` | a known pack magic, version 1, reserved = 0, and Kind 3, or Kind 0 with a record-store magic |
| Units | each entry's stored bytes, splittable; the per-entry header is a gap, or its own unit in a file with more than two headers per `MinSize` bytes | each Kind 3 zstd frame, and each compressed record-store payload; raw payloads are left as FastCDC gaps |
| Opaque when | entries overlap the header, a block table or each other; block-chain bounds exceeded | payloads overlap other than identically; an unknown record codec |

A pack file of any other kind or version is built without a format and patched as a plain file.

`uop-v1` keeps the per-entry header out of the data unit because it holds metadata (a FILETIME in the 12-byte
headers) that the client's packer rewrites on every build even when the data is identical; on the
7.0.114.0 → 7.0.118.46 client update every entry of `gumpartLegacyMUL.uop` and `tileart.uop` changed only there. Where
headers are sparse, each is a gap, so every entry's data is its own piece; where they are dense (`artLegacyMUL.uop`,
`tileart.uop`), each header is a unit grouped with its small neighbours, so the chunk count stays bounded.

## Degrading, never failing

On the client, any plugin exception (other than the caller's cancellation) or a chunk list that does not tile the
file makes that file indexed as plain and uncached, with warning `format-plugin-failed`. A manifest naming a format
id the client has not registered indexes the file as plain with `format-not-registered`. The install stays
byte-identical; only delta efficiency is lost.

The release builder is stricter: data exceptions (`InvalidDataException`, `EndOfStreamException`,
`FormatException`, `OverflowException`) from `GetChunks` fall back to plain with warning `build.formatFallback`; any
other exception, any exception from `Detect`, or a list that does not tile the file fails the build.

## Registering

Launchers add plugins to `PatchClientOptions.Formats`; the CLI registers both in
`ChunkFerry.CLI/Formats/DefaultFormats.cs`. A new plugin needs: its package, a frozen id, tiling and Detect tests on
synthetic files (plus real-data tests gated on an environment variable), a fuzz-style test for malformed input,
and a [benchmark](contributing/benchmarks.md) row showing that updates download no more with
the plugin than without it (bundle bytes + chunk list).
