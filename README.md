# ChunkFerry

CDN-only delta patching for game clients: a .NET SDK for launchers and the `chunkferry` command-line tool (with a
terminal UI) for publishing. Players download only the parts of files that changed, straight from a plain CDN or
bucket; every release is signed with your key; an interrupted update resumes safely. It works with any
game's files, and has extra support for Ultima Online (vanilla UOP/MUL clients and ModernUO client packs).

- **Game and shard owners:** start with the [quickstart](docs/shard-owner-quickstart.md), then the hosting guide for your CDN.
- **Launcher developers:** read the [SDK integration guide](docs/sdk-integration.md) and the
  [MinimalLauncher sample](samples/MinimalLauncher/README.md).
- **All documentation:** [chunkferry.dev](https://chunkferry.dev) or [docs/](docs/README.md), including [signing and keys](docs/signing-and-keys.md),
  [troubleshooting](docs/troubleshooting.md) and the [CLI reference](docs/cli-reference.md).
- **Security issues:** report them privately, as described in [SECURITY.md](SECURITY.md).

```bash
chunkferry init shard --quickstart --source ./game --target dir:./cdn
```

## Packages

| Package | Purpose |
|---|---|
| `ChunkFerry.Common` | Chunking, release manifest, hashing and signing primitives. |
| `ChunkFerry.SDK` | The client engine a launcher uses to patch, scan, verify and repair an install. |
| `ChunkFerry.Formats.Uop`, `ChunkFerry.Formats.UoPack` | Format plugins for UO `.uop` containers and ModernUO client packs. |

## Building from source

```bash
dotnet build -v q -clp:ErrorsOnly
dotnet test --output minimal
dotnet run --project ChunkFerry.CLI -- --help
```

Contributors: [dev-docs/](dev-docs/README.md) covers the design, architecture, release format, format plugins and
testing. Pull requests target `main` and are squash-merged.

See [LICENSE](LICENSE).
