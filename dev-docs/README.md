# Developer documentation

For people working on ChunkFerry itself. If you want to *use* ChunkFerry, start with [docs/](../docs/README.md)
instead.

| Page | What it covers |
|---|---|
| [Design](design.md) | Goals, non-goals, the 1.0 release criteria, and the design decisions as built. |
| [Architecture](architecture.md) | Projects and dependency rules, the SDK by pipeline stage, the patch pipeline, the CLI. |
| [Release format](release-format.md) | What is on the CDN: `channel.json`, `manifest.json.zst`, `chunks.bin.zst`, bundles, signatures, client state. |
| [Format plugins](format-plugins.md) | The plugin contract, unit tiling, the `uop-v1` and `uopack-v1` plugins, writing a new one. |
| [Testing](testing.md) | Test projects and infrastructure, crash tests, real-data tests, benchmarks, CI. |
| [Benchmarks](benchmarks.md) | Generated delta measurements on real UO data (release criterion 5). |
| [Game updates](game-updates.md) | What update packs and content boundaries save on real updates of other games, and where they do not help. |

## Getting started

Requires the .NET 11 SDK (pinned in `global.json`).

```bash
dotnet build -v q -clp:ErrorsOnly
dotnet test --output minimal
dotnet run --project ChunkFerry.CLI -- --help
```

## Contributing

- **Branches and pull requests.** Work on a branch and open a pull request against `main`; pull requests are
  squash-merged, so the PR title becomes the commit on `main`. Use [Conventional Commits](https://www.conventionalcommits.org/)
  for PR titles (`feat(sdk): ...`, `fix(cli): ...`, `docs: ...`), with `!` for breaking changes.
- **CI must be green** on Windows and Linux (macOS is off for now), including the NativeAOT publish and the quickstart smoke test.
- **Public API.** Every package records its public surface in `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`.
  Adding or changing public API fails the build until the file is updated; keep the surface small, since it is
  frozen at 1.0.
- **Changelog.** User-visible changes get a line under `## [Unreleased]` in [CHANGELOG.md](../CHANGELOG.md).
- **Docs move with code.** A new command, exit code or error code needs its entry in `docs/` (the docs tests check
  commands and exit codes).

## Invariants

Breaking one of these is a bug even if every test passes:

- `fastcdc-v1` boundaries, the `uop-v1` / `uopack-v1` tilings, and the `chunks.bin.zst` layout are wire formats. Never
  change them in place; add a new id or version.
- Every manifest path goes through `ManifestPath` before any file I/O; nothing is written outside the install root
  or the managed set.
- Untrusted binary input (signatures, manifests, chunk tables, containers, client state) is bounded before
  allocation.
- A range response must be HTTP 206 with a matching `Content-Range`.
- JSON is `System.Text.Json` source-generated (the CLI is NativeAOT).
- `ChunkFerry.Common` and `ChunkFerry.SDK` contain no game-specific code.
