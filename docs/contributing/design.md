# Design: goals, release criteria and decisions

What ChunkFerry 1.0 is for, what it promises, and the design decisions behind it, as built. When this page and the
code disagree, the code (and its tests) is the authority and this page is the bug.

## Goals

ChunkFerry lets a game or shard owner ship client files to players from **any static CDN or bucket** (no self-hosted
web server), with players downloading only what changed, safely.

Primary users in 1.0:

1. ModernUO shard owners distributing the **vanilla Ultima Online client files** (UOP/MUL).
2. ModernUO shard owners distributing the **ModernUO client pack** (ClassicUO pack format 1.x).
3. Owners of any other game, whose tools can say where the pieces of an asset file start.
4. Launcher authors integrating the SDK from NuGet.

Nothing in `ChunkFerry.Common` or `ChunkFerry.SDK` depends on UO or ClassicUO;
UO knowledge lives only in the `ChunkFerry.Formats.*` plugins and the CLI's presets.

## Non-goals (1.0)

- Protecting assets from players (the client holds any key). The chunk table reserves a per-chunk `transform` byte
  for a future reversible per-chunk transform; 1.0 writes and accepts only `0`. A release that uses a later one names
  it in [`requires`](../release-format.md#required-features), so 1.0 clients can say they are too old.
- Launcher self-update, and a first-party player launcher.
- Server-side delta computation or any dynamic server. Version-to-version patches ([update packs](#update-packs)) are static
  files, and never the only way to update.
- Client-side byte-identical recompression of compressed content.
- netstandard, Unity, or .NET versions below 11.

## Release criteria

Every criterion must hold for 1.0, each proven by an automated test unless marked (manual). The
[release checklist](release-checklist.md) maps each one to its evidence, and a test keeps the two in step.

1. **Resumable:** killing the process at any point during `patch`, then re-running, completes the patch
   and leaves no file in a mixed state. Data recorded at a checkpoint is not downloaded again; only what arrived
   since the last checkpoint (about 16 MiB or 2 seconds) is.
2. **Tamper-evident:** a manifest whose signature does not verify against the configured public key(s) is
   rejected before any file is touched; a downloaded chunk or file whose hash mismatches is never committed.
3. **Contained:** no manifest content can cause a read, write or delete outside the install root, or of a
   path outside the managed set.
4. **Repair:** `repair` restores every managed file to the manifest state and leaves unmanaged files
   (overrides, player config) byte-identical.
5. **Formats:** delta patching works for UOP containers and ModernUO packs (frame/record level), measured on
   real data: with the plugin, an update downloads no more than without it, counting the bundle bytes and the chunk
   list (`chunks.bin.zst`), on every measured upgrade (manual: the
   [benchmark report](benchmarks.md)).
6. **Hosting:** end-to-end patch succeeds against Cloudflare R2 (single-range) and one multi-range host
   (manual for real CDNs; automated against an in-process HTTP server emulating both).
7. **Cross-platform:** CI green on Windows and Linux; CLI AOT binaries for win-x64, win-arm64, linux-x64 and linux-arm64.
   macOS is supported in code but tested by hand and has no binary, while GitHub's macOS runners are unavailable.
8. **Owner tool:** a shard owner can go from an empty folder to a published, signed channel using only the
   CLI/TUI and the quickstart (manual walkthrough).

## Decisions

### Chunking: `fastcdc-v1`, frozen

FastCDC with the gear table of jotfs/fastcdc-go and normalization 2, pinned by Go-generated test vectors in
`tools/testvectors`. Boundaries are a wire format: they never change under the same algorithm id. The chunker
fills its buffer completely before cutting, so cut points depend only on the bytes, never on short reads. Default
sizes are 16 / 64 / 256 KiB (min / average / max); on real UO packs 16 KiB and 64 KiB averages gave the same delta,
and 64 KiB gives 4x smaller chunk tables.

### Hashes

SHA-256 for chunk and file identity (hardware-accelerated, built into .NET).

### Whole-install matching

The client matches the release's chunks against **every local managed file**, not only the file at the same path,
and caches local chunk lists in `.chunkferry/chunkcache.bin`, keyed by relative path, size, last-write time and the
format id the list was cut with. On real packs this cut a reshuffling upgrade from 648 MB (same-path) to 85 MB.

### Hosting: per-version chunk bundles

A release is static files: `channel.json`, a signed `manifest.json.zst`, a binary chunk table (both zstd-compressed) and bundles of
independent zstd frames, deduplicated across files and ordered by first use. Clients fetch HTTP ranges, coalescing
neighbours (gap ≤ 64 KiB), with multipart multi-range requests only on hosts configured as capable. A download is split
into about 24 requests of 4 to 32 MiB, so the six parallel connections finish at about the same time. A range request
must return 206 with a matching `Content-Range`; a 200 is an error. See [release format](../release-format.md).

Each version folder is self-contained, so any old version can be deleted. The format also lets a release read bundles of
earlier versions; 1.0 clients support it, but the 1.0 tool does not write it, because publishing that way needs rules for
which old versions may still be deleted.

### Update packs

Chunks alone cost too much when a change is small and spread out: one changed byte per chunk downloads every chunk, and the
chunk list of a large game is itself megabytes. So `publish` also makes [update packs](../release-format.md#update-packs) from the last
three published versions: the lists as a difference, and each changed chunk as a zstd patch against old chunks.

- The builder finds the old data by content anywhere in the old version (`OldDataFinder`: sampled rolling hashes), so data that
  moved, was renamed or was split between files still patches. That search is not part of the format.
- Packs only add. Any problem on the client (a changed local file, a missing or stale pack) falls back to whole chunks, per
  chunk where possible. A problem while publishing is a warning.
- Decoding is plain zstd with old data as the prefix: no recompression on the player's machine.

### Supplied boundaries

The owner can say where the pieces of an uncompressed file start (`ReleaseBuildOptions.Boundaries`, `.boundaries` files,
`defaults.boundaries`), for files whose pieces are moved around. The manifest format id is `pieces-v1`; clients take the cuts from the
saved release or the new chunk table, so no plugin is needed and the owner's tool can change its layout freely. Pieces under 16 KiB are
grouped, so moving those relies on update packs.

### Signing

ECDSA P-256 / SHA-256 (built into .NET on every OS, AOT-safe). Signatures are detached JSON envelopes
(`manifest.json.zst.sig`, `channel.json.sig`) that carry an algorithm id, so another algorithm can be added without a
format break, and hold an array of signatures so an old key can endorse a new one during rotation. The SDK requires
a valid signature by default (`RequireSignature = true`); the launcher supplies the trusted public keys.

`channel.json` binds the channel to one manifest: it names its `channelId` (checked against
`PatchClientOptions.ExpectedChannelId`), the SHA-256 of the current `manifest.json.zst` (checked after the manifest's own
signature), and a `sequence` that every write raises. Each install records the highest sequence it was updated from
and refuses a lower one of the same channel, so a replayed older `channel.json` cannot downgrade it. It also refuses a
release loaded by version, unless it is the installed one. `PatchClientOptions.MinimumChannelSequence` lets a launcher
refuse an old `channel.json` on a new install, which has no record.

Versions only go forward. To take back a release, `republish` publishes the files of an earlier version as a new one, with
delete entries for what later versions added, so no command points a channel at an older version.

### Managed set

The managed set is what a release owns: either exactly the listed files (packs), or glob `include`/`exclude` rules
(vanilla UO, where player files sit next to client files). The client never reads for repair, writes or deletes
outside it, except its own `.chunkferry/` directory. It deletes only tombstoned files inside the managed scope
(tombstones carry forward, so version jumps still remove dropped files) and files that block a new managed path
that this install previously managed, files it installed from the same channel that the release no longer lists at all (a
path that became a folder can have no tombstone), plus, where the disk holds both, the old spelling of a path renamed only in letter
case or Unicode form (the builder writes no tombstone for that; the client finds it in its own state). It deletes any of
these only while its content is exactly what the client installed: a file the player edited or added is never deleted.
Every path goes through `ManifestPath` validation; one bad path rejects the whole manifest, and so do two paths that
differ only in letter case or Unicode normalization (`ManifestPath.PortableComparer`).

### Format plugins

A plugin recognises one container format and cuts its files on unit boundaries (UOP entry data, pack zstd frames and
compressed records), so an unchanged unit is copied from the local file and a changed one is downloaded as the
server's stored bytes. Fetch, staging and commit stay the plain engine's; the installed file is byte-identical to
the published one and verified by its SHA-256. Format ids (`uop-v1`, `uopack-v1`) and their tiling are frozen
like the chunker. See [format plugins](../format-plugins.md).

### Converter requirements (ModernUO packs)

Plugins only pay off if the pack converter (in ClassicUO, not this repository) keeps builds stable:

1. Atlas and animation page assignment is append-only: a sprite keeps its page and position; new sprites go to free
   space or new pages.
2. A change in one zstd frame never shifts the decoded bytes of later frames (fixed slots or padding per section).
3. Identical input gives identical output (ordering, no timestamps in payloads).

### Crash safety

Downloads stage under `.chunkferry/staging/` on the install volume. Before the first rename, a commit journal lists
every pending `(staged → final)` move; on start a present journal is replayed to completion before anything else
reads the install. For a file the player may edit (`CreateOnly`, `UpdateIfNotModified`) the journal also records what was
on disk, so the replay keeps a file that was edited or created after the crash. A disk-space preflight runs before
downloading. Network requests retry with exponential backoff and jitter. Staged data is flushed to disk and recorded
about every 16 MiB or 2 seconds and on cancellation, so a re-run resumes from there. All staged data is flushed before
the journal is written.

### Platform and dependencies

All projects target `net11.0`. The core uses only built-in zstd, SHA-256, ECDSA and source-generated
`System.Text.Json`; the S3 client is a hand-rolled SigV4 signer. The CLI is NativeAOT. Owner credentials use DPAPI on
Windows and environment variables or a `0600` file elsewhere.

### Owner tool

The CLI is the API and the TUI is a thin shell over the same services. Commands: `init` (with `--quickstart`),
`status`, `build`, `publish`, `promote`, `republish`, `keygen`, `key export`, `key import`, `sign`, `files`, `versions cleanup`, and the
player-side `patch`, `repair`, `scan` and `verify`. See the [CLI reference](../cli-reference.md).

## Known limitations

The full list is in [troubleshooting](../troubleshooting.md#known-limitations).
