using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.Common.Storage;
using PatchSync.SDK.Storage;

namespace PatchSync.SDK.Signing;

/// <summary>
/// Reads a small signed file that has no loader of its own (<c>channel.json</c>): the file, then its <c>.sig</c>, checked
/// with the same trusted keys as the manifest.
/// </summary>
internal static class VerifiedBlobReader
{
    /// <summary>Largest file accepted, in bytes; channel.json is a small pointer file.</summary>
    public const int MaxBlobBytes = 1024 * 1024;

    /// <summary>
    /// Returns the bytes of <paramref name="path"/>, verified by <paramref name="verifier"/> when it is not null and
    /// unverified otherwise. Storage errors on <paramref name="path"/> itself propagate unchanged.
    /// </summary>
    /// <exception cref="InvalidReleaseException">The file is over <see cref="MaxBlobBytes"/>.</exception>
    /// <exception cref="ManifestSignatureException">The signature is missing, malformed, untrusted or invalid.</exception>
    public static async Task<ReadOnlyMemory<byte>> ReadAsync(IStorageProvider storage, string path,
        SignatureManifestVerifier? verifier, CancellationToken ct)
    {
        var bytes = await CappedRead.ReadAsync(storage, path, MaxBlobBytes, ct).ConfigureAwait(false);
        if (bytes.Length > MaxBlobBytes)
            throw new InvalidReleaseException($"{path} exceeds the {MaxBlobBytes}-byte limit.");
        if (verifier is not null)
            await verifier.VerifyFileAsync(storage, path, bytes, ct).ConfigureAwait(false);
        return bytes;
    }
}
