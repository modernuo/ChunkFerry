using ChunkFerry.Common.Release;

namespace ChunkFerry.SDK.Release;

/// <summary>A verified, validated release. <paramref name="VersionPrefix"/> is provider-relative, e.g. "versions/1.3/".</summary>
public sealed record LoadedRelease(ReleaseManifest Manifest, ChunkTable Chunks, string VersionPrefix, string ManifestSha256)
{
    /// <summary>
    /// Set only by the client's release loads when the manifest passed an <see cref="IAuthenticatingManifestVerifier"/>;
    /// unauthenticated releases are refused when signatures are required. A <c>with { ... }</c> copy keeps the value.
    /// </summary>
    internal bool Authenticated { get; init; }

    /// <summary>The decompressed manifest.json.zst, kept so the client can save the release as a base for update packs; empty for a release built by hand.</summary>
    internal ReadOnlyMemory<byte> ManifestJson { get; init; }

    /// <summary>True when it was read, and checked, from the install's own saved release.</summary>
    internal bool IsInstalledSnapshot { get; init; }

    /// <summary>Patches from the installed release, when it was loaded for an install with a matching update pack.</summary>
    internal UpdatePatches? Patches { get; init; }

    /// <summary>Set by <see cref="UpdatePatches.Apply"/>.</summary>
    internal PatchedFetch? Patched { get; init; }

    /// <summary>
    /// The channel whose <c>channel.json</c> named this release (<see cref="Client.ChunkFerryClient.GetCurrentReleaseAsync"/>);
    /// null for a release loaded by version.
    /// </summary>
    public string? ChannelId { get; internal init; }

    /// <summary>
    /// The <c>sequence</c> of that <c>channel.json</c>; null for a release loaded by version. Patch and repair refuse a
    /// sequence lower than the one the install recorded for the same channel.
    /// </summary>
    public long? ChannelSequence { get; internal init; }

    /// <summary>Provider-relative path of bundle <paramref name="index"/>, in this release or an earlier one beside it.</summary>
    /// <exception cref="InvalidReleaseException">
    /// The bundle is an earlier release's, but <see cref="VersionPrefix"/> does not end in <c>versions/{version}/</c>.
    /// </exception>
    internal string BundlePath(int index)
    {
        var bundle = Manifest.Bundles[index];
        if (bundle.Version is null) return VersionPrefix + bundle.Path;
        var own = ReleaseLayout.VersionPrefix(Manifest.Version);
        if (!VersionPrefix.EndsWith(own, StringComparison.Ordinal)
            || (VersionPrefix.Length > own.Length && VersionPrefix[^(own.Length + 1)] != '/'))
            throw new InvalidReleaseException(
                $"The release uses bundles of version '{bundle.Version}', so it must be loaded from '{own}', not '{VersionPrefix}'.");
        return VersionPrefix[..^own.Length] + ReleaseLayout.VersionPrefix(bundle.Version) + bundle.Path;
    }
}
