# ChunkFerry documentation

ChunkFerry delivers game client updates from a plain CDN or bucket: players download only the parts of files that
changed, every release is signed with your key, and an interrupted update resumes safely. It works with any game's
files, and has extra support for Ultima Online (vanilla UOP/MUL clients and ModernUO client packs).

## Start here

- [Packaging game files](packaging-game-files.md): how to keep your files compressed on disk and still ship small updates.
- [Preparing assets](preparing-assets.md): smaller textures, sound, models and code before you publish, with settings per engine.
- [Quickstart](quickstart.md): download `chunkferry`, go from an empty folder to a published,
  signed channel, then publish and promote versions, and go back to an earlier one.
- [SDK integration guide](sdk-integration.md): add ChunkFerry to a launcher: packages and format plugins, the
  patch flow, trusted keys, progress, download size, cancel and resume, repair, errors.

## Hosting

One guide per CDN, each with the same sections: bucket and public URL, CLI profile values, CORS, cache rules, range
requests, compression, cost notes.

- [Cloudflare R2](hosting-cloudflare-r2.md) (the reference host)
- [AWS S3 + CloudFront](hosting-aws-s3-cloudfront.md)
- [Bunny](hosting-bunny.md)

## Reference

- [Signing and keys](signing-and-keys.md): key generation, key ids, backups, key rotation, verification in the CLI
  and the SDK, and the threat model.
- [CLI reference](cli-reference.md): every command and option, JSON output, exit codes, error and warning codes,
  credentials, managed rules.
- [Release format](release-format.md): every file on the CDN and in the client's own folder, for tools that read or check releases.
- [Format plugins](format-plugins.md): how plugins make updates of container files smaller, and how to write one.
- [Game updates](game-updates.md): measured download sizes on real games, and where update packs do not help.
- [Troubleshooting](troubleshooting.md): what each exit code means, common problems and fixes, known limitations.

## Security

- [Security policy](../SECURITY.md): how to report a vulnerability privately, what is in scope, and which versions
  get fixes.

## Releases

- [Changelog](../CHANGELOG.md): what each release added, changed and removed.

## Contributing

- [Contributing](contributing/README.md): building, pull requests, design, architecture, testing and the release checklist.
