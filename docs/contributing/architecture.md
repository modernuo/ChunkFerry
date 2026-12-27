# Architecture

## Projects and dependency rules

```
ChunkFerry.CLI ────────────┐   owner tool: commands + TUI, NativeAOT
   │                       │
   ├─> ChunkFerry.Formats.Uop     ─┐
   ├─> ChunkFerry.Formats.UoPack  ─┤   format plugins: reference only the SDK
   │                               ▼
   └─────────────────────> ChunkFerry.SDK     client engine, release builder, storage providers
                                   │
                                   ▼
                           ChunkFerry.Common  chunking, release formats, hashing, signing, storage abstraction
```

- **Common and SDK know no game.** No UO or ClassicUO type, path or preset may appear in them. UO knowledge lives in
  the `Formats.*` plugins and in the CLI's preset names.
- **Plugins** reference only the SDK (and through it Common) and ship as their own packages.
- **The CLI is the API, the TUI is a shell.** Every TUI action calls the same service a CLI command calls; screens
  hold no logic (`TuiArchitectureTests` enforces this).
- `samples/MinimalLauncher` uses only the public SDK surface, as a launcher would.

## ChunkFerry.Common

| Folder | Contents |
|---|---|
| `Chunking/` | `FastCDCChunker` (`fastcdc-v1`, frozen), `IChunker`, chunker registry. |
| `Release/` | `ReleaseManifest` (JSON), `ChunkTableFormat` (`chunks.bin.zst`), `BundleWriter`, `ChunkCodec` (zstd frames), managed-set rules and globs. |
| `Manifest/` | `ManifestPath`: the single gate every manifest path passes before any file I/O. |
| `Signing/` | ECDSA P-256 keys, key ids, signature envelopes and their verifier. |
| `Hashing/`, `Storage/` | `Hash256`, hashing streams; the `IStorageProvider` abstraction. |

## ChunkFerry.SDK

The client engine, organised by pipeline stage:

| Folder | Role |
|---|---|
| `Client/` | `ChunkFerryClient`, the public entry point: `GetChannelAsync`, `GetUpdateAsync`, `GetCurrentReleaseAsync`, `GetReleaseAsync`, `PatchAsync`, `ScanAsync`, `VerifyAsync`, `RepairAsync`. |
| `Release/` | `ManifestLoader` (fetch, verify, parse a release into `LoadedRelease`), `ReleaseBuilder` (owner side: chunk, deduplicate, bundle), `UpdatePackBuilder` and `UpdatePackLoader` (updates from an earlier release). |
| `Signing/` | Signature verification of fetched blobs, and the release guard. |
| `Install/` | Install lock, `state.json`, path guard (no link out of the root). |
| `Commit/` | Commit journal and its replay after a crash; files-in-use probe. |
| `Index/` | Local chunk index over every managed file, and its on-disk cache. |
| `Planning/` | `PatchPlanner`: per file, which chunks to copy locally, fetch, or delete. |
| `Fetch/` | `BundleRangePlanner` (coalesced HTTP ranges) and `ChunkFetcher` (parallel range download, verify, deliver). |
| `Staging/` | `.part` files, slot records, disk-space preflight, resume snapshot. |
| `Storage/`, `Net/` | Local and HTTP storage providers (strict 206 / `Content-Range`, multipart ranges), retry policy. |
| `Formats/` | `IFormatPlugin`, `FormatRegistry`, `UnitTiler`. |
| `Engine/` | `PatchEngine`, which runs the pipeline below; fault points for crash tests. |

### Patch pipeline

`PatchEngine.RunAsync` (shared by patch and repair):

1. **Lock** the install root (`.chunkferry/lock`).
2. **Replay** a leftover commit journal to completion, so the install is never seen half-committed.
3. **Load state** (`state.json`; bad content is treated as absent with a warning).
4. **Index** every local managed file into chunk lists, from the cache where size and mtime still match, with
   format plugins where registered. Repair starts with an empty cache.
5. **Open staging** and verify what an interrupted earlier run already staged.
6. **Plan**: for each release file, reuse local chunks, fetch the rest, and work out deletes.
7. **Preflight** disk space and links, then **copy** local chunks into `.part` files and **fetch** the rest as
   coalesced ranges, verifying each chunk's length and SHA-256 before it is written.
8. **Verify** every staged file's SHA-256.
9. **Commit**: write the journal, move staged files into place, apply deletes, save state, clean up.

Every step after 5 is resumable: a crash at any fault point (`Engine/FaultPoints.cs`) and a re-run finish the patch
without downloading checkpointed data again. A checkpoint runs about every 16 MiB or 2 seconds, so a crash can lose
that much. Cancellation keeps what was fetched.

## ChunkFerry.CLI

| Folder | Role |
|---|---|
| `Commands/` | Command-line parsing and `CliHost` (exit codes, human output). |
| `Services/` | The services behind every command (release, publish, credentials, ...). |
| `Workspace/` | The owner's workspace: config, versions, channel state, build lock, transactions. |
| `Build/` | Building a version from a source folder, build comparison, progress. |
| `Publishing/`, `Storage/`, `Cdn/` | Upload plan, S3 (SigV4) and local targets, Cloudflare purge, `channel.json`. |
| `Signing/` | Key storage (DPAPI or portable), signing artifacts, trust for player-side commands. |
| `Formats/` | Registers the plugins and maps managed-set preset names (`vanilla-uo`, `uo-pack`). |
| `TUI/` | The terminal UI: an update/render loop over the same services. |

## Cross-cutting rules

- `ManifestPath` validates every manifest path before any file I/O; nothing is written outside the install root or
  the managed set.
- Untrusted binary input (signatures, manifests, chunk tables, containers, client state) is bounded before
  allocation.
- JSON is source-generated `System.Text.Json` (the CLI is NativeAOT; `tools/release/check-aot-warnings.sh` keeps it
  warning-free).
- Public API is tracked per package in `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`; an unrecorded change
  fails the build. Package validation compares against the previous release once 1.0 ships.
