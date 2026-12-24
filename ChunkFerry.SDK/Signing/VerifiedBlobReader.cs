using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.SDK.Signing;

/// <summary>Reads a small signed file (<c>channel.json</c>) and checks its <c>.sig</c> with the manifest's trusted keys.</summary>
internal static class VerifiedBlobReader
{
    public const int MaxBlobBytes = 1024 * 1024;

    /// <summary>A null <paramref name="verifier"/> returns the bytes unverified.</summary>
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
