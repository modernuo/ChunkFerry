# Release format

What `chunkferry publish` writes to the CDN and what the SDK reads. Everything is a static file; any host that serves
HTTP byte ranges works. All binary integers are little-endian.

## Layout

```
{channel}/channel.json                            current version pointer (short cache TTL)
{channel}/channel.json.sig                        signature envelope over channel.json
{channel}/versions/{ver}/manifest.json.zst        files, managed rules, chunking parameters, bundle list
{channel}/versions/{ver}/manifest.json.zst.sig    signature envelope over manifest.json.zst
{channel}/versions/{ver}/chunks.bin.zst           chunk records and per-file chunk lists
{channel}/versions/{ver}/bundles/0000.cfb         concatenated independent zstd frames
```

Names come from `ReleaseLayout` (`ChunkFerry.Common/Release/ReleaseLayout.cs`). Everything under `versions/{ver}/`
is immutable once published, so it can be cached forever; only `channel.json` and its signature change.

## `channel.json`

Written by `chunkferry publish` and `republish` (`ChunkFerry.CLI/Cdn/ChannelJson.cs`; `promote` only stages a version
locally, and the following `publish` writes channel.json). The SDK reads the fields below and ignores
everything else (`ChannelParser.Parse`), so the CLI may add fields freely:

| Field | Rule |
|---|---|
| `channelId` | 1 to 128 printable ASCII characters, no space, `/` or `\`. Compared with `ExpectedChannelId` when set. |
| `sequence` | int64, at least 1. Each write uses max(the target's current value, the workspace's record) + 1. |
| `current.version` | One valid path segment, so it can only address `versions/{version}/`. |
| `current.manifestSha256` | 64 lowercase hex digits: SHA-256 of the exact `manifest.json.zst` bytes of that version. |
| `current.releaseSha256` | Optional. SHA-256 of the version's [snapshot](#update-packs). |
| `current.updates` | Optional. The version's [update packs](#update-packs): `[{"from": "<manifest SHA-256>", "size": n, "sha256": "<index file SHA-256>"}]`. |
| `current.requires` | Optional. The manifest's `requires`, so a client can refuse the version before it requests anything else. |

The first four are required; an invalid optional field makes the file invalid.

```json
{"schemaVersion":1,"channelId":"prod","sequence":3,"current":{"version":"1.2.0","manifestUrl":"versions/1.2.0/manifest.json.zst",
 "manifestSha256":"<64 hex>","publishedAt":"...","size":123,"fileCount":4},"available":[...],"updatedAt":"..."}
```

## Compressed metadata

`manifest.json.zst` and `chunks.bin.zst` are each exactly one zstd frame (`ReleaseMetadata`,
`ChunkFerry.Common/Release/ReleaseMetadata.cs`) with a window of at most 8 MiB. Sizes, SHA-256 pins and signatures cover
the compressed bytes as served, so a client checks them before it decompresses anything. Decompression is bounded: 64 MiB
for the manifest, `chunkTable.rawSize` for the chunk table. Truncated, trailing or concatenated data is rejected.

To read a manifest by hand: `zstd -dc manifest.json.zst`.

## `manifest.json.zst`

Compact, source-generated JSON (`ReleaseManifest`, `ChunkFerry.Common/Release/ReleaseManifest.cs`):

| Field | Meaning |
|---|---|
| `schemaVersion` | `1`. Readers reject any other value; a higher one means the client is too old. |
| `version`, `buildDate` | Release identity. |
| `chunking` | Algorithm id (`fastcdc-v1`) and min / average / max size and normalization the client must index with. |
| `chunkTable` | `path`, `size`, `sha256`, `chunkCount` and `rawSize` of `chunks.bin.zst`. Size and hash are of the compressed file and are checked first; `rawSize` is the exact decompressed size. |
| `bundles` | `path` and `size` of each bundle, in index order, and `version` when it belongs to an earlier release ([below](#bundles-of-earlier-releases)). |
| `files` | Per file: `path`, `size`, `sha256`, `strategy`, optional `format` (plugin id), strategy-override flag, and `executable` ([below](#executable-files)). Index *i* matches file list *i* in `chunks.bin.zst`. |
| `files[].strategy` | `Delta`, `CreateOnly`, `UpdateIfNotModified` or `Delete`. `AlwaysCompressed` and `HashCheck` are also valid and mean the same as `Delta`; `build` writes them only when the owner chose them. |
| `managed` | Required. The managed set: exact (only listed files) or glob `include`/`exclude` rules. |
| `metadata` | Optional string map for the owner. |
| `requires` | Optional. [Features](#required-features) a client must know to install the release. |

### Executable files

`executable: true` marks a program; it is omitted otherwise. The builder decides from the file's first bytes (ELF, Mach-O,
or a `#!/` script), never from the build machine's file permissions, so a release built on Windows is the same. On Linux
and macOS the client gives a flagged file execute permission wherever it has read permission, on patch and on repair.
Windows clients ignore the flag.

## `chunks.bin.zst`

The layout below is the decompressed content. `ChunkTableFormat` (`ChunkFerry.Common/Release/ChunkTableFormat.cs`). Every count is checked against the manifest and
bounded by the bytes present before anything is allocated.

```
header (24 bytes)
  0  magic        "CFCT"
  4  version      u16 = 1
  6  flags        u16 = 0
  8  chunkCount   u32  (= manifest chunkTable.chunkCount)
 12  fileCount    u32  (= manifest files count)
 16  totalRefs    u32  (sum of all file list lengths)
 20  reserved     u32 = 0
chunk record × chunkCount (56 bytes each)
  0  sha256           32 bytes, of the uncompressed chunk
 32  bundle           u32  index into manifest bundles
 36  offset           u64  byte offset of the zstd frame in that bundle
 44  compressedLength u32
 48  length           u32  uncompressed length
 52  transform        u8 = 0 (none; other values are reserved, see below)
 53  parameters       3 bytes = 0 (for the transform)
file list × fileCount
  count u32, then count × u32 chunk indices, in file order
```

No trailing bytes are allowed.

## Bundles (`.cfb`)

A bundle is nothing but independent zstd frames back to back (`BundleWriter`); the index lives in `chunks.bin.zst`. Each
unique chunk is stored once per release, in order of first use, so a fresh install reads bundles sequentially and a
delta coalesces neighbouring chunks into one range. A bundle rolls over at the target size (64 MiB by default). The
client decompresses each frame, checks its length and SHA-256, and only then stages it.

### Bundles of earlier releases

A `bundles` entry may carry `version`: the bundle is then `versions/{version}/{path}` of the same channel, and chunks are
read from it as usual. A release's own bundles (no `version`) are still numbered from `0000` without gaps. An entry must
name another version, use a canonical `bundles/NNNN.cfb` path and appear once; the release must be loaded from its own
`versions/{ver}/` folder.

Clients support this from 1.0 so that a later tool can stop uploading unchanged chunks again. **The 1.0 tool never writes
such entries and refuses to publish them**: every version folder it makes is self-contained and can be deleted on its own.

## Update packs

An update pack holds what an install of one earlier release needs to become this one. It is an addition: a client
without that earlier release, or whose files were changed, uses the manifest, the chunk table and the bundles. The two
files are named by the first 16 hex digits of the earlier release's `manifest.json.zst` SHA-256:

```
versions/{version}/updates/{from16}.cfu   index: snapshot difference and patch list, downloaded whole
versions/{version}/updates/{from16}.cfb   patch frames, downloaded by range like a bundle
```

**Snapshot** (`ReleaseSnapshot`): a release's manifest JSON and chunk table in one block, little-endian: `"CFRS"`,
version u16 = 1, zero u16, JSON length u32, the JSON exactly as `manifest.json.zst` decompresses, then chunk, file and
reference counts (u32 each) and the table as columns: SHA-256s; lengths (u32); compressed lengths (u32); bundle steps
(varint, 0 = same bundle as the chunk before); gaps (varint, 0 = right after the frame before, or at the start of a new
bundle); and per file a reference count and its references (varint, 0 = the next chunk not used yet, *n* = the
chunk *n* places before that one). Unsigned varints are LEB128. Two releases of one game differ in few places of this layout.

**Index** (`UpdatePackFormat`): `"CFUP"`, version u16 = 1, zero u16, u32 stored size and raw size of the snapshot
difference, the same two for the patch list, u64 size of the `.cfb`; then the two zstd frames. The difference decodes with
the earlier release's snapshot as its zstd prefix and gives the new snapshot. The patch list is varints: the patch
count, then per patch the chunk index (as the step from the one before, minus 1), the frame length, and the number of base
parts (1 to 1024). A part is a piece of an earlier release's chunk: its index (zigzag step from the part before), start and
length, both in KiB (length 0 = up to the end of the chunk).

**Patch frame**: a zstd frame of the chunk, decoded with its base parts, concatenated in the listed order, as
the prefix. The base may be at most 8 MiB. The result must have the SHA-256 the chunk table names.

**Window**: a frame with a prefix uses the smallest power of two that covers prefix and content, at most 2^27 for the
snapshot difference; larger releases get no pack.

**Trust**: `channel.json` pins the index file (`sha256`) and the rebuilt snapshot (`releaseSha256`), so its signature stands in
for the manifest's. The client uses packs only from a `channel.json` it verified with its own `TrustedKeys` (with
`RequireSignature = false`, for development, it checks no signature at all); with a
custom `ManifestVerifier` it always loads the manifest. The `.cfb` needs no pin, since every chunk is checked.

## Signature envelopes

`SignatureEnvelope` (`ChunkFerry.Common/Signing/`): a JSON array of `{ "alg": "ecdsa-p256-sha256", "keyId": "...",
"sig": "<base64>" }`, where `keyId` is the first 16 hex characters of the SHA-256 of the public key's SPKI DER. A file is accepted when any
signature verifies against a trusted key. During rotation the old and new keys sign independently.
A launcher must already trust the new public key before the author retires the old one.
`channel.json.sig` also keeps the signatures of the `channel.json` it replaced. See [signing and keys](signing-and-keys.md).

## Client state

Everything the SDK keeps lives in `{installRoot}/.chunkferry/` (`InstallLayout`): `lock`, `state.json`, `chunkcache.bin`,
`staging/`, `journal.json` and `release.bin`.

`release.bin` is the installed release's snapshot: `"CFIR"`, the 64 hex digits of its `manifest.json.zst` SHA-256, and a zstd
frame. The next update starts from it. It is used only when the result has the `releaseSha256` that `channel.json`
names, so a damaged or edited one just means a full manifest download.

`state.json` (`InstallState`, `Format` 2) holds the last committed `Version`, its `ManifestSha256`, `UpdatedUtc`,
`ManagedFiles`, `OriginalHashes` (the hash each file had when installed), and `ChannelId` + `ChannelSequence`: the
channel and highest `channel.json` sequence the install was updated from. Both are null until a release loaded from
`channel.json` is installed, set together, and kept when the installed release is repaired by version.
`OtherChannels` retains the highest sequences for up to 64 previously used channels.
Patch, repair and scan refuse a lower sequence for any remembered channel. On an install following a channel,
a release loaded by version must match `ManifestSha256`. An oversized, corrupt or unknown-format state or
journal is treated as absent, with a warning.

## Required features

`requires` lists what a client must know beyond this page: at most 32 different names of 1 to 64 characters out of
`a-z 0-9 . -`. The builder writes what the release really uses, and `publish` and `republish` copy the list to `channel.json`.
A client that does not know a name refuses the release as too new (`ClientTooOldException`), which is not the same as a damaged one.
It checks the list only after the file's signature, so nobody else can send players to a "new launcher". A malformed list
makes the file invalid. **1.0 defines no features**, so it writes no list and refuses every name.

Chunk transforms will be added this way. Each gets its own `transform` value and feature name, which never change meaning;
the three parameter bytes belong to it. Value 1 is never valid in a file (the SDK uses it in memory). A chunk's SHA-256 is always
of its original bytes, so installed files stay exactly what was published.

## File paths

Paths in a manifest are relative and use `/`. A client refuses the whole release if one of them has an empty, `.` or `..`
part, a control character or one of ``\ : * ? " < > | % #``, a part that ends with a dot or space, a Windows device name such as
`CON`, the reserved `.chunkferry` folder or `.pstmp` ending, more than 1024 characters, or a file or folder name over 255 bytes
in UTF-8 (the limit of most Linux file systems). Two paths may not differ only in letter case or Unicode normalization.

## Compatibility rules

- `fastcdc-v1` boundaries, the `uop-v1` / `uopack-v1` tilings and Detect rules, and the `chunks.bin.zst` v1 layout are
  frozen. A change ships under a new id or version, and readers reject what they don't know.
- Readers reject unknown `schemaVersion`, chunk-table versions, non-zero flags and reserved bytes, rather than guess.
- Unknown JSON fields in `channel.json` are ignored, so clients without update packs keep working; the manifest has a fixed schema per `schemaVersion`.
