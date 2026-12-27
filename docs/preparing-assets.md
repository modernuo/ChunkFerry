# Preparing assets

How to make your textures, sound, models and code small before you publish them. This decides the size of the first download
and of the game on disk. How assets are put together in files decides the size of updates; that is
[packaging game files](packaging-game-files.md).

**ChunkFerry never changes your files.** Players get exactly the bytes you publish. Every step here that lowers quality
is your choice, made in your own build, and only your eyes and ears can tell whether the result is good enough.

## Start here

1. **Find what is big.** Sort your build folder by size and start at the top. For most assets the biggest win is a smaller
   picture or a shorter sound: half the width and height is a quarter of the texture.
2. **Do not ship WAV music or speech.** Use Opus or Ogg Vorbis, or your engine's compressed setting.
3. **Use GPU texture formats for 3D** (BC7 or BC1 on desktop, ASTC on mobile), and lossless WebP or PNG for 2D art and UI.
4. **Keep the package compressed, one asset at a time.** Not everything as one stream, and not everything uncompressed.
5. **Keep what you made.** Encode an asset again only when its source or settings change, with the same tool version.
6. **Build twice and compare** ([how](#check-that-your-build-is-repeatable)).

## Textures for 3D

GPU formats store each block of pixels in a fixed number of bits, and the graphics card reads them directly. They are lossy.

| Texture | Desktop format | Bits per pixel |
|---|---|---|
| Colour, no transparency, size matters most | BC1 | 4 |
| Colour, better quality, or with transparency | BC7 | 8 |
| Normal map | BC5 | 8 |
| One channel (mask, roughness) | BC4 | 4 |
| HDR | BC6H | 8 |
| Anything on mobile | ASTC, 4x4 to 12x12 blocks | 8 to 0.89 |

BC7 and BC6H need a [Direct3D 11 class GPU](https://learn.microsoft.com/en-us/windows/win32/direct3d11/texture-block-compression-in-direct3d-11).
BC1 is half the size of BC7 before any further compression, so try it on opaque textures and look for blocky gradients.

Ship only the formats of the platform the build is for.

### Smaller textures with RDO

An encoder with **rate-distortion optimisation (RDO)** picks blocks that look almost as good but repeat more often, so they
compress better afterwards. The result is a normal BC or ASTC texture: the game needs no changes. The size in memory stays the
same. The download shrinks because ChunkFerry compresses it; the installed file shrinks only if your package is
compressed too.

| Tool | Formats |
|---|---|
| Unreal Engine (Oodle Texture, built in) | BC |
| [bc7enc_rdo](https://github.com/richgel999/bc7enc_rdo) (open source) | BC1 to BC7 |
| [astcenc](https://github.com/ARM-software/astc-encoder/blob/main/Docs/RDO.md) (open source), `-rdo-lambda` | ASTC |
| [Basis Universal](https://github.com/BinomialLLC/basis_universal) (open source) | Its own formats, converted to BC or ASTC when the game loads |
| [Game Asset Conditioning Library](https://github.com/microsoft/Game-Asset-Conditioning-Library) (open source) | BC1 to BC5, BC7 |

**What it costs.** Quality, and more the harder you push. The author of bc7enc_rdo states 10 to 50% smaller files.
[A guide](https://walcht.github.io/walcht/guides/ktx-bcn-playground.html) by the developer who added RDO to the KTX tools shows two photos,
34% and 47% smaller. The second, with a stronger setting, fell from 45 to 34 dB, a large loss. We have not measured these tools ourselves.

- Start low, then raise the setting until you see damage, and go one step back.
- Use a lower setting for normal maps; errors show in the lighting.
- Changing the setting later changes every texture, so choose it before your first release.
- Look at textures in the game, on smooth gradients, skin, sky and text, not only at a dB number.

## 2D art, pixel art and UI

- **Use lossless WebP or PNG.** GPU formats damage sharp edges, text and pixel art.
- Large painted backgrounds can be lossy WebP or JPEG, if you see no difference.
- These files take little disk space, but the full width x height x 4 bytes in memory once loaded.
- **Do not repack atlases for every build.** When all sprites move, the whole atlas is new. Keep positions fixed, add new sprites
  in free space or in a new atlas, and use one atlas per feature or level instead of one for everything.

## Sound

General compression does little for WAV. In Endless Sky, 39.6 MB of WAV files became 33.7 MB with zstd at level 19, only 15%
smaller (our measurement).

- **Music, speech, long sounds:** Opus or Ogg Vorbis. 16-bit stereo WAV at 44.1 kHz is about 1,400 kbit/s; the Opus project
  [recommends](https://wiki.xiph.org/Opus_Recommended_Settings) 96 to 128 kbit/s for stored stereo music and 24 kbit/s for mono speech.
- **Short effects played often:** a light format such as ADPCM or QOA. They are lossy, larger than Vorbis and cheap to play.
- **Must be lossless:** FLAC, if your engine can play it.
- Use mono for sounds placed in the world, and cut silence.
- Encode once from the original. Do not turn an MP3 into Opus; that loses quality twice.

## Models and animation

- Remove what nobody sees: extra UV sets, unused vertex colours, bones and blend shapes, and detail levels you never show.
- Store vertices with fewer bits (quantisation). It is lossy: check large models and seams between parts.
- glTF: [gltfpack](https://github.com/zeux/meshoptimizer/blob/master/gltf/README.md) quantises models and animations. `-cc` also
  compresses them. Your loader must support the glTF extensions it uses.
- Animation: remove keyframes that change nothing. Check feet and hands, where small errors show first.

## Text, data and scripts

- Plain text compresses very well: Endless Sky's text files go from 10.8 to 2.9 MB in the download (our measurement). Leave small
  files as they are.
- For large tables, a compact binary format or a pack that compresses each table saves disk space.
- Write JSON in a fixed key order, without a build date in every file.

## Video

Video is already compressed, so nothing shrinks it afterwards. Choose resolution and bitrate with care, and do not encode it
again when nothing changed: the new file is a full download. Scenes rendered by the game cost far less than recorded ones.

## Code

- Do not use an executable packer. It compresses the program as one stream, so a small change alters most of it.
- Keep large assets out of the program file, and leave debug symbols out of the release. Keep a copy of them for crash reports.
- .NET builds are [repeatable by default](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/compiler-options/code-generation#deterministic),
  but the commit id is built in, so every commit changes every DLL you build. Set `IncludeSourceRevisionInInformationalVersion` to `false`
  to stop that, and use a fixed SDK version and folder.

## Engine settings

Names are from the engines' documentation in December 2026. Look for them in your version.

### Unity

- **Textures:** in the platform tab of the import settings choose
  [DXT1 (BC1), BC7 or BC6H on desktop, ASTC on mobile](https://docs.unity.com/en-us/engine/6000.0/manual/materials-and-shaders/textures/textures-getting-started/texture-compression-formats/texture-choose-format-by-platform).
  Lower *Max Size* first.
- **Crunch** makes DXT and ETC textures [smaller on disk](https://docs.unity.com/en-us/engine/6000.3/manual/materials-and-shaders/textures/textures-getting-started/texture-compression-formats/fundamentals).
  It is lossy, slow to build and unpacked by the CPU when loading.
- **Sound:** [Vorbis for music and longer sounds, ADPCM for short noisy ones](https://docs.unity.com/en-us/engine/6000.0/manual/audio/reference/class-audio-clip),
  and *Force To Mono* where stereo adds nothing.
- **Models:** [*Mesh Compression*](https://docs.unity.com/en-us/engine/6000.6/manual/analysis/graphics-performance-profiling/compressing-mesh-data-optimization/configure-mesh-compression)
  makes files smaller; look at your models afterwards. For animation,
  [*Anim. Compression*](https://docs.unity.com/en-us/engine/6000.0/manual/assets-and-media/asset-types/models/importing/class-animation-clip)
  *Optimal* lets Unity choose the method.
- **Player build:** on Windows, macOS and Linux the [*Compression Method*](https://docs.unity.com/en-us/engine/6000.6/manual/building-and-publishing/build-settings/build-profiles-reference)
  *Default* means no compression. Use **LZ4HC** for a smaller game on disk. It compresses blocks of 128 KB, not single assets,
  so data that moves changes the blocks after it. Put content that changes often in its own asset bundles.
  We have not measured a Unity game built with LZ4HC yet.
- **Asset bundles and Addressables:** LZ4. Unity recommends LZMA for bundles on a CDN because it makes the smallest download, but
  that counts only full downloads: with LZMA a small change can replace the whole bundle.
- **Repeatable builds:** [no dates in bundle names, the same settings on every build machine](https://docs.unity.com/en-us/engine/current/manual/building-and-publishing/build-deterministic-builds/assetbundles-addressables).

### Unreal Engine

- **Textures:** Oodle Texture is on by default, [with RDO at lambda 30](https://dev.epicgames.com/documentation/unreal-engine/oodle-texture-in-unreal-engine).
  Change it per texture or texture group with *Lossy Compression Amount*. Epic suggests 5 to 20 for normal maps. It does not cover ASTC.
- **Sound:** [Bink Audio](https://dev.epicgames.com/documentation/en-us/unreal-engine/importing-audio-files) is the default. Check that no large sound is set to PCM.
- **Packages:** keep [compression](https://dev.epicgames.com/documentation/unreal-engine/oodle-data) on. Epic recommends 256 KB blocks for Oodle.
- Publish the whole new build. You do not need patch `.pak` files: ChunkFerry finds the difference, and old and patched copies of an asset would
  both stay on disk.

### Godot

- **2D:** import mode [*Lossless*](https://docs.godotengine.org/en/stable/tutorials/assets_pipeline/importing_images.html) (the default), or *Lossy* for large backgrounds.
- **3D:** *VRAM Compressed* (the default for 3D). *High Quality* uses BC7 instead of BC1 and BC3, or ASTC on mobile.
- *Basis Universal* gives very small files with lower quality. It is the mode with an RDO setting (*Rdo Quality Loss*).
- **Sound:** [Ogg Vorbis for music, speech and long effects; WAV for short ones](https://docs.godotengine.org/en/stable/tutorials/assets_pipeline/importing_audio_samples.html).
  Imported WAV files become QOA by default, about 5 times smaller than PCM.
- Godot recommends turning off *Compress Binary Resources* for [the smallest patches](https://docs.godotengine.org/en/stable/tutorials/export/exporting_pcks.html).
  Leave it on unless those resources change often: each one is compressed alone, so unchanged ones cost nothing.
- Exports are not fully repeatable, says the same page. Keep the project's `.godot/imported` folder on your build machine, so unchanged
  assets are not imported again.
- Publish the full new `.pck`, not a patch `.pck`.

### MonoGame and FNA

- **MonoGame textures:** *TextureFormat* `Compressed` for 3D, `Color` for 2D. `Color` is raw pixels, so
  turn on [`/compress`](https://docs.monogame.net/articles/getting_started/tools/mgcb.html), which is off by default. It compresses each `.xnb` file on its own with LZ4, which suits updates.
- **MonoGame sound:** import music as a song, which is compressed. Sound effects are raw PCM at quality `Best`, the default; a lower quality gives ADPCM.
- **MonoGame builds:** `/incremental` builds only content that changed.
- **FNA:** its authors [advise against XNB for new projects](https://fna-xna.github.io/docs/0:-FAQ/). It
  [loads files directly](https://fna-xna.github.io/docs/5:-FNA-Extensions/): PNG or QOI for 2D, DDS for 3D, Ogg Vorbis or QOA
  for songs. Sound effects can only be WAV, so keep them short and mono.

### Electron and other web-based apps

- An `.asar` file [is not compressed](https://github.com/electron/asar), so images and sound need compressed formats: WebP, Opus, WebM.
- Leave out development packages, source maps and languages you do not support.
- The Electron runtime is a large part of a small game. Upgrade it when you need to, not with every release.

## What makes updates large

| Change | What players download |
|---|---|
| New engine or encoder version, or a new quality setting for everything | Most assets, although the game looks the same |
| Exporting unchanged assets again with a tool that is not repeatable | Those assets |
| A repacked atlas | The whole atlas |
| Many assets compressed as one stream | Most of the file after the change |
| A new encryption key or random value per build | Everything encrypted with it |
| A date, commit or build number in every file | Part of every file |

Some of these are worth it. Do them together, in one large update, instead of one per release.

## Check that your build is repeatable

Build the same source twice into two empty folders and compare them:

```
chunkferry analyze ./build-b ./build-a
```

It should find almost nothing to download. Files that it lists change without a reason: look for dates, random ids or an order that differs.
Then compare your next release with the last one in the same way ([reference](cli-reference.md#chunkferry-analyze)).
