using System.Security.Cryptography;
using System.Text.Json;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Common.Storage;
using PatchSync.SDK.Storage;

namespace PatchSync.SDK.Release;

/// <summary>
/// Loads a release: manifest.json (size-capped, verified on its raw bytes, then parsed and validated),
/// then chunks.bin (pinned by the manifest's size and SHA-256, then parsed and validated).
/// </summary>
internal static class ManifestLoader
{
    public const long MaxManifestSize = 64L * 1024 * 1024;

    /// <summary>Loads the release stored under <paramref name="versionPrefix"/>.</summary>
    /// <param name="versionPrefix">
    /// Provider-relative directory of the release, e.g. <c>versions/1.3/</c>, or empty when the provider is rooted
    /// at it. Must be a valid manifest path (no <c>..</c>, not rooted).
    /// </param>
    /// <param name="expectedVersion">
    /// The version the caller asked for (one path segment). The manifest's <c>version</c> must equal it, so an old
    /// manifest served under a newer version's path (a stale cache or a rollback attack) is rejected.
    /// </param>
    /// <exception cref="InvalidReleaseException">The release is malformed, inconsistent or not the expected version.</exception>
    /// <exception cref="ManifestVerificationException">The verifier rejected manifest.json.</exception>
    public static async Task<LoadedRelease> LoadAsync(
        IStorageProvider storage, string versionPrefix, string expectedVersion, IManifestVerifier verifier, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(versionPrefix);
        ArgumentNullException.ThrowIfNull(expectedVersion);
        ArgumentNullException.ThrowIfNull(verifier);
        if (!ReleaseValidator.IsValidVersion(expectedVersion))
            throw new ArgumentException($"Invalid version '{expectedVersion}'.", nameof(expectedVersion));
        if (versionPrefix.Length > 0 && !versionPrefix.EndsWith('/')) versionPrefix += "/";
        if (versionPrefix.Length > 0 && !ManifestPath.IsValid(versionPrefix[..^1], out var reason))
            throw new ArgumentException($"Invalid version prefix '{versionPrefix}': {reason}.", nameof(versionPrefix));

        var manifestPath = versionPrefix + ReleaseLayout.ManifestFileName;
        var manifestBytes = await CappedRead.ReadAsync(storage, manifestPath, MaxManifestSize, ct);
        if (manifestBytes.Length > MaxManifestSize)
            throw new InvalidReleaseException($"manifest.json exceeds the {MaxManifestSize}-byte limit.");

        // Raw bytes first: nothing is parsed, and chunks.bin is not requested, until the verifier accepts.
        await verifier.VerifyAsync(new ManifestVerificationContext(manifestPath, manifestBytes, storage), ct);
        var authenticated = verifier is IAuthenticatingManifestVerifier;

        ReleaseManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(manifestBytes, ReleaseManifestJson.TypeInfo);
        }
        catch (JsonException ex)
        {
            throw new InvalidReleaseException($"manifest.json is not valid: {ex.Message}");
        }
        if (manifest is null) throw new InvalidReleaseException("manifest.json is empty.");
        ReleaseValidator.Validate(manifest);
        if (!string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal))
            throw new InvalidReleaseException(
                $"manifest.json is for version '{manifest.Version}', but version '{expectedVersion}' was requested (stale CDN cache?)");

        var pin = manifest.ChunkTable;
        var tableBytes = await CappedRead.ReadAsync(storage, versionPrefix + pin.Path, pin.Size, ct);
        if (tableBytes.Length != pin.Size
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(tableBytes)), pin.Sha256, StringComparison.Ordinal))
            throw new InvalidReleaseException("chunks.bin does not match manifest (stale CDN cache?)");

        var table = ChunkTableFormat.Read(tableBytes, pin.ChunkCount, manifest.Files.Count);
        ReleaseValidator.Validate(manifest, table);

        return new LoadedRelease(manifest, table, versionPrefix, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)))
        {
            Authenticated = authenticated,
        };
    }
}
