# ChunkFerry documentation

ChunkFerry delivers game client updates from a plain CDN or bucket: players download only the parts of files that
changed, every release is signed with your key, and an interrupted update resumes safely. It works with any game's
files, and has extra support for Ultima Online (vanilla UOP/MUL clients and ModernUO client packs).

## Start here

- For a game with its own asset files, [content boundaries](cli-reference.md#content-boundaries) can make updates smaller.
- [Shard owner quickstart](shard-owner-quickstart.md): download `chunkferry`, go from an empty folder to a published,
  signed channel, then publish, promote and roll back versions.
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
- [Troubleshooting](troubleshooting.md): what each exit code means, common problems and fixes, known limitations.

## Security

- [Security policy](../SECURITY.md): how to report a vulnerability privately, what is in scope, and which versions
  get fixes.

## Releases

- [Changelog](../CHANGELOG.md): what each release added, changed and removed.
- [Release checklist](release-checklist.md): each 1.0 release criterion and the test or manual step that proves it,
  the owner-only release steps, decisions awaiting owner sign-off, and known limitations.
