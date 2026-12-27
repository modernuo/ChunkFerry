# Security policy

## Reporting a vulnerability

Report vulnerabilities privately through GitHub Security Advisories:
[report a vulnerability](https://github.com/modernuo/ChunkFerry/security/advisories/new) (the repository's
**Security** tab, **Report a vulnerability**). Do not open a public issue, pull request or discussion for a
suspected vulnerability.

Include the affected version or commit, the component (SDK, CLI, a format plugin), steps or a file that reproduces
the problem, and the impact you expect. We aim to acknowledge reports within a week, keep you updated while we work
on a fix, and credit you in the advisory unless you ask us not to.

## Scope

In scope: anything that lets a release a player did not get from the shard owner's key reach their install, or lets
untrusted input harm the machine running ChunkFerry. In particular:

- **Signature bypass:** a client with trusted keys (and `RequireSignature`, the default) accepting a release, manifest
  or channel file that was not signed by one of those keys, or installing bytes the signed manifest does not describe.
- **Path traversal and containment:** a manifest, journal or container making the SDK or CLI read, write or delete
  outside the install folder or outside the release's managed set, including through symbolic links or junctions.
- **Replay:** a client accepting a signed release, channel file or journal in a way the docs say it refuses: an older
  `channel.json` of the channel it was updated from, one below the launcher's `MinimumChannelSequence`, or another
  channel's when `ExpectedChannelId` is set. What these checks do not cover, such as a new install without a minimum, is
  in the [threat model](docs/signing-and-keys.md#threat-model).
- **Parser denial of service:** a manifest, signature, chunk table, bundle or game container (UOP, client pack) that
  makes ChunkFerry allocate unbounded memory, hang, or crash instead of failing with an error.

Out of scope: a compromised signing key or owner machine, hosts that ignore the documented HTTP requirements, the
known limitations listed in [troubleshooting](docs/troubleshooting.md), and denial of service by a CDN that simply
withholds data.

## Supported versions

Security fixes are released for the latest 1.x version. Update to it before reporting, if you can.

| Version | Supported |
|---|---|
| Latest 1.x | Yes |
| Older 1.x, pre-release builds | No |
