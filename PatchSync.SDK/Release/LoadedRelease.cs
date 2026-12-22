using PatchSync.Common.Release;

namespace PatchSync.SDK.Release;

/// <summary>A verified, validated release. <paramref name="VersionPrefix"/> is provider-relative, e.g. "versions/1.3/".</summary>
public sealed record LoadedRelease(ReleaseManifest Manifest, ChunkTable Chunks, string VersionPrefix, string ManifestSha256)
{
    /// <summary>
    /// Set only by the client's release loads when the manifest passed an <see cref="IAuthenticatingManifestVerifier"/>;
    /// unauthenticated releases are refused when signatures are required. A <c>with { ... }</c> copy keeps the value.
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
