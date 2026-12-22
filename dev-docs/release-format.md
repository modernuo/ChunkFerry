# Release format

What `patchsync publish` writes to the CDN and what the SDK reads. Everything is a static file; any host that serves
HTTP byte ranges works. All binary integers are little-endian.

## Layout

```
{channel}/channel.json                        current version pointer (short cache TTL)
{channel}/channel.json.sig                    signature envelope over channel.json
{channel}/versions/{ver}/manifest.json        files, managed rules, chunking parameters, bundle list
{channel}/versions/{ver}/manifest.json.sig    signature envelope over manifest.json
{channel}/versions/{ver}/chunks.bin           chunk records and per-file chunk lists
{channel}/versions/{ver}/bundles/0000.psb     concatenated independent zstd frames
```

Names come from `ReleaseLayout` (`PatchSync.Common/Release/ReleaseLayout.cs`). Everything under `versions/{ver}/`
is immutable once published, so it can be cached forever; only `channel.json` and its signature change.

## `channel.json`

Written by `patchsync publish` / `promote` / `rollback` (`PatchSync.CLI/Cdn/ChannelJson.cs`). The SDK reads only
`current.version` (required) and `channelId` (optional) and ignores everything else (`ChannelInfo.Parse`), so the
CLI may add fields freely. The version must be one valid path segment, so it can only address `versions/{version}/`.

## `manifest.json`

Source-generated JSON (`ReleaseManifest`, `PatchSync.Common/Release/ReleaseManifest.cs`):

| Field | Meaning |
|---|---|
| `schemaVersion` | `1`. Readers reject any other value. |
| `version`, `buildDate` | Release identity. |
| `chunking` | Algorithm id (`fastcdc-v1`) and min / average / max size and normalization the client must index with. |
| `chunkTable` | Path, size, SHA-256 and chunk count of `chunks.bin`. The client checks size and hash before parsing. |
| `bundles` | Path and size of each bundle, in index order. |
| `files` | Per file: `path`, `size`, `sha256`, `strategy`, optional `format` (plugin id) and strategy-override flag. Index *i* matches file list *i* in `chunks.bin`. |
| `managed` | Required. The managed set: exact (only listed files) or glob `include`/`exclude` rules. |
| `metadata` | Optional string map for the owner. |

## `chunks.bin`

`ChunkTableFormat` (`PatchSync.Common/Release/ChunkTableFormat.cs`). Every count is checked against the manifest and
bounded by the bytes present before anything is allocated.

```
header (24 bytes)
  0  magic        "PSCT"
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
 52  transform        u8 = 0 (reserved for a future per-chunk transform)
 53  reserved         3 bytes = 0
file list × fileCount
  count u32, then count × u32 chunk indices, in file order
```

No trailing bytes are allowed.

## Bundles (`.psb`)

A bundle is nothing but independent zstd frames back to back (`BundleWriter`); the index lives in `chunks.bin`. Each
unique chunk is stored once per release, in order of first use, so a fresh install reads bundles sequentially and a
delta coalesces neighbouring chunks into one range. A bundle rolls over at the target size (64 MiB by default). The
client decompresses each frame, checks its length and SHA-256, and only then stages it.

## Signature envelopes

`SignatureEnvelope` (`PatchSync.Common/Signing/`): a JSON array of `{ "alg": "ecdsa-p256-sha256", "keyId": "...",
"sig": "<base64>" }`, where `keyId` is the first 16 hex characters of the SHA-256 of the public key's SPKI DER. A file is accepted when any
signature verifies against a trusted key. Two entries let an old key endorse a new one during rotation. See
[signing and keys](../docs/signing-and-keys.md).

## Client state

Everything the SDK keeps lives in `{installRoot}/.patchsync/` (`InstallLayout`): `lock`, `state.json` (last committed
release and the hashes it installed), `chunkcache.bin`, `staging/` and `journal.json`. Every file there is
untrusted input too: an oversized, corrupt or unknown-version state or journal is treated as absent, with a warning.

## Compatibility rules

- `fastcdc-v1` boundaries, the `uop-v1` / `uopack-v1` tilings and Detect rules, and the `chunks.bin` v1 layout are
  frozen. A change ships under a new id or version, and readers reject what they don't know.
- Readers reject unknown `schemaVersion`, chunk-table versions, non-zero flags and reserved bytes, rather than guess.
- Unknown JSON fields in `channel.json` are ignored; the manifest has a fixed schema per `schemaVersion`.
