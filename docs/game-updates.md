# Game updates: what update packs and boundaries save

Measured by hand on 2026-12-24 on public releases of several games and on ModernUO client packs, on Windows with zstd level 19. The generated numbers for Ultima Online data are in [benchmarks](contributing/benchmarks.md).

## Real updates

Each row is a full run: build both versions, install the old one, update through the SDK, then compare every installed
file with the new version. *Before* is the download without an [update pack](release-format.md#update-packs), *now* with one;
both include the manifest and chunk lists.

| Update | Before | Now |
|---|---|---|
| YARG, one nightly build to the next (Unity) | 2.53 MB | 0.22 MB |
| YARG 0.14 to 0.15, with a new engine version (Unity) | 74.88 MB | 32.00 MB |
| Endless Sky | 4.35 MB | 0.52 MB |
| OpenRA | 28.32 MB | 4.72 MB |
| Thrive (Godot) | 14.65 MB | 9.03 MB |
| Thrive, with content boundaries | 13.34 MB | 9.02 MB |
| Pioneer, seven months of changes | 104.85 MB | 72.61 MB |
| Bomber, archives compressed by the engine (Unreal) | 366.20 MB | 360.80 MB |
| ModernUO pack `classic` 1.7 to 1.7.1 | 0.68 MB | 0.06 MB |
| ModernUO pack `classic` 1.6 to 1.7 | 3.11 MB | 2.50 MB |

## Compared with sending files

What the same update costs when a launcher downloads the whole game again, or only the files that changed. Measured on
2026-12-27 on public Windows releases. Both zips are made with the strongest standard (Deflate) setting. The ChunkFerry column is
every byte a local web server sent, with the manifest, signatures and chunk lists, and the installed files were then compared with the new version.

| Update | Whole game, zipped | Changed files, zipped | ChunkFerry |
|---|---|---|---|
| OpenRA playtest 20261011 to 20261026 | 73.2 MB | 35.6 MB | 4.6 MB |
| Endless Sky 0.11.3 to 0.11.4 | 354 MB | 6.4 MB | 0.5 MB |
| YARG 0.14.0 to 0.15.0, with a new engine version | 119 MB | 108 MB | 32.0 MB |

`.pdb` debug files, which `build` leaves out by default, are not counted in any column. 1 MB is 1,048,576 bytes, as `chunkferry` prints it.

## Moved and changed assets

A made-up 24 MB archive whose assets are put in a different order. With
[content boundaries](cli-reference.md#content-boundaries) the build knows where each asset starts.

| Assets | Before | Before, with boundaries | Now | Now, with boundaries |
|---|---|---|---|---|
| 2 KB each | 24.02 MB | 24.02 MB | 0.68 MB | 0.55 MB |
| 32 KB each | 24.02 MB | 0.03 MB | 0.04 MB | under 0.01 MB |
| Mixed sizes | 4.21 MB | 0.14 MB | 0.01 MB | under 0.01 MB |

## Where it does not help

- **Changed assets that are compressed inside the file.** Unchanged ones cost nothing, but a changed asset usually has new
  bytes throughout, so patches find little to reuse and it is downloaded whole. This covers Unreal archives compressed with
  Oodle and the map pieces of ModernUO client packs. [Packaging game files](packaging-game-files.md) shows how to keep this small.
- **Files the build does not know were dropped.** A renamed file is patched from its old name only when the release was built with
  the previous version's manifest, as `publish` does (`ReleaseBuildOptions.PreviousManifest` in the SDK).
- **New content.** It has to be downloaded in any case.

## Scan speed

Cutting and hashing 1 GiB of a game archive in memory, on a quiet 24-thread machine:

| | GB/s |
|---|---|
| Cut and hash, one thread | 1.16 |
| SHA-256 alone, one thread | 2.29 |
| Cut and hash, 2 / 4 / 8 parts of the file at once | 2.32 / 4.63 / 7.71 |

Hashing is about half of the time, so a faster (SIMD) chunker could at most double the speed of one thread, and would need a
new chunking format. Different files are already scanned at the same time.
