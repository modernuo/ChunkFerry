using PatchSync.Common.Release;

namespace PatchSync.SDK.Release;

/// <summary>A verified, validated release. <paramref name="VersionPrefix"/> is provider-relative, e.g. "versions/1.3/".</summary>
public sealed record LoadedRelease(ReleaseManifest Manifest, ChunkTable Chunks, string VersionPrefix, string ManifestSha256)
{
    /// <summary>
    /// Set only by <see cref="Client.PatchSyncClient.GetReleaseAsync"/> (and the other release loads), when the manifest passed an <see cref="IAuthenticatingManifestVerifier"/>.
    /// A release built by hand, or loaded with a verifier that does not authenticate, is not authenticated and is refused
    /// when signatures are required. A <c>with { ... }</c> copy keeps the value, even when it replaces members: the flag
    /// guards against a release that skipped verification, not against the calling code, which already holds the
    /// verified release.
    /// </summary>
    internal bool Authenticated { get; init; }

    /// <summary>
    /// The channel whose <c>channel.json</c> named this release (<see cref="Client.PatchSyncClient.GetCurrentReleaseAsync"/>);
    /// null for a release loaded by version.
    /// </summary>
    public string? ChannelId { get; internal init; }

    /// <summary>
    /// The <c>sequence</c> of that <c>channel.json</c>; null for a release loaded by version. Patch and repair refuse a
    /// sequence lower than the one the install recorded for the same channel.
    /// </summary>
    public long? ChannelSequence { get; internal init; }
}
