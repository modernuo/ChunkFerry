# CLAUDE.md

Guidance for Claude Code in this repository.

## Project

ChunkFerry is a .NET SDK + CLI for CDN-only delta patching of game client files. 1.0 works with any game's files
(update packs, content boundaries) and has optional plugins for Ultima Online: vanilla UO client files (UOP/MUL) and
the ModernUO client pack format. Common/SDK must never depend on UO or ClassicUO code. Judge general delta work on
real non-UO games, not UO packs ([results](docs/game-updates.md)).

## Read first

- **[docs/](docs/README.md)** (tracked, public, published on chunkferry.dev): user guides, plus the release wire format
  and format plugins. **[docs/contributing/](docs/contributing/README.md)**: design and release criteria, architecture,
  testing, benchmarks. Keep both accurate when code changes; the docs tests check their links. A new page also needs a
  sidebar entry in `site/.vitepress/config.mts`.
- **`internal-docs/`** (gitignored, local only, never push): the working spec and history.
  - `DECISIONS.md`: the v1 spec, decisions D1–D15 with amendments. It wins over every other doc; when it changes,
    update `docs/contributing/design.md` to match.
  - `RULINGS.md`: decisions made on the owner's behalf during P1–P8 (later ones override earlier).
  - `IMPLEMENTATION_PLAN.md` and `plans/`: roadmap P1–P8 and phase plans. `GAP_ANALYSIS.md`: what is missing.
  - Background research (may be outdated): `ANALYSIS.md`, `SIMILAR_TOOLS_RESEARCH.md`, `BUNDLE_FORMAT_ANALYSIS.md`.
  - Tracked files must never link into `internal-docs/` (CI does not have it).
- ModernUO pack format: `C:\Repositories\classicuo\docs\dev\pack-format.md`; sample packs: `C:\Repositories\uo-packs`.

## Workflow

- `main` is protected by convention: work on a branch, open a PR, squash-merge. PR titles use Conventional Commits.
- Never commit `.claude/settings.local.json`, `internal-docs/` or `.superpowers/` (all gitignored).
- Public API changes need `PublicAPI.Unshipped.txt` updates; user-visible changes need a CHANGELOG line.

## Build and test

```bash
dotnet build -v q -clp:ErrorsOnly
dotnet test --output minimal
dotnet test --project <csproj> --output minimal   # single project
dotnet run --project ChunkFerry.CLI -- --help
```

- All projects are `net11.0` (see `global.json`, `Directory.Build.props`, `Directory.Packages.props`).
- Tests that need proprietary UO data read `CHUNKFERRY_UO_CLIENT`, `CHUNKFERRY_UO_CLIENT_OLD`, `CHUNKFERRY_UO_PACKS` and skip when unset.

## Layout

```
ChunkFerry.CLI      → owner tool: commands + TUI (thin shell over the same services); Formats/ registers the format
                      plugins (DefaultFormats) and maps managed-set preset names
ChunkFerry.SDK      → client engine: Release (build, manifest load/verify), Fetch (range planning + download), Index (local
                      chunk index + cache), Planning, Staging, Commit (journal + replay), Install (lock + state), Formats
                      (IFormatPlugin contract, FormatRegistry, UnitTiler); also storage providers. No game-specific code.
ChunkFerry.Common   → chunking (FastCDC), release manifest + chunk-table/bundle formats, hashing, storage abstractions
ChunkFerry.Formats.* → format plugins (separate packages, reference only the SDK): Uop (`uop-v1`, UO .uop containers,
                      plus the vanilla-uo managed preset); UoPack (`uopack-v1`, ModernUO client packs: Kind 3 zstd
                      frames and compressed record-store records, plus the uo-pack managed preset)
```

## Invariants

- `fastcdc-v1` chunk boundaries are a wire format: never change them (Go test vectors in `tools/testvectors`).
- Every manifest path goes through `ManifestPath` before any file I/O; nothing is written outside the install root or the managed set.
- Untrusted binary input (signatures, manifests, chunk tables, containers, client state) is bounded before allocation.
- Range responses must be HTTP 206 with a matching `Content-Range`.
- JSON is System.Text.Json source-generated (the CLI is NativeAOT).
