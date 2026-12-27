# Packaging game files for small updates

How your tools pack assets decides how big your updates are, more than any setting in ChunkFerry. You can keep your files
compressed on the player's disk and still have small updates. The rule:

> **Compress each asset on its own, even inside one big file, and tell ChunkFerry where the assets start.**

An asset that did not change then keeps exactly the same bytes. It costs players nothing, even when it moved inside the
file. Only changed and new assets are downloaded.

## Choose how to compress

| How the file is packed | On disk | Updates |
|---|---|---|
| Each asset compressed on its own | Small | Small: only assets that changed |
| Assets not compressed | Large | Smallest: often only the changed part of an asset |
| Many assets compressed together as one stream | Smallest | **Large: one change can alter everything after it** |

The first row suits most games. ModernUO client packs work this way: a pack is 1.1 GB instead of 3.9 GB, and two real updates
were 0.06 MB and 2.5 MB ([measurements](game-updates.md)).

Leave data uncompressed only where disk space does not matter or the file is small. ChunkFerry compresses every download
itself, so leaving out LZ4 or zip does not make downloads bigger. Raw sound and pictures are different: they need their own formats, see
[preparing assets](preparing-assets.md).

## Rules for your build tools

1. **Never compress several assets as one stream.** That includes "solid" archives and compressing a finished pack file again.
2. **Tell ChunkFerry where assets start**, with a `.boundaries` file or a record size
   ([content boundaries](cli-reference.md#content-boundaries)). This works for compressed assets too.
3. **Split very large assets.** When a compressed asset changes, it is usually downloaded whole. A 50 MB map stored as separately
   compressed blocks of about 256 KB costs only the blocks that changed. The file gets slightly bigger.
4. **Make builds repeatable.** The same input must give the same bytes: no timestamps, random ids or changing order. Keep the
   compression library's version and level fixed; a new version can change every asset.
5. **Reuse compressed assets** whose source did not change instead of compressing them again. This also makes builds faster.
6. **Keep offsets and hashes in one table**, not in every asset's header. Otherwise moving one asset changes all of them.
7. **Do not encrypt or sign the whole file** with a key or random value that changes for each build: every byte changes.

## Game engines

- **Unity:** build asset bundles with LZ4, which compresses in blocks. Avoid LZMA, which compresses the bundle as one stream.
  Several smaller bundles update better than one large one.
- **Unreal Engine:** pak and IoStore files are compressed in blocks, and a changed asset is downloaded again. Turning
  compression off gives smaller updates, but a larger install.
- **Godot:** the `.pck` file itself is not compressed, so it already updates well.
- **Zip-based formats:** zip compresses each file on its own, which is fine. Use a tool that keeps order and timestamps fixed.

## Check your own game

Compare two versions of your game files:

```
chunkferry analyze ./game-1.1 ./game-1.0
```

It lists the files that cost players most and marks those compressed as one stream ([reference](cli-reference.md#chunkferry-analyze)).
`build` gives the same warnings.
