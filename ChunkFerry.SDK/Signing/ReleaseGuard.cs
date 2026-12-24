using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.SDK.Signing;

/// <summary>Refuses a release that was not authenticated when signatures are required.</summary>
internal static class ReleaseGuard
{
    /// <exception cref="ManifestSignatureException">Signatures are required and the release was not authenticated.</exception>
    public static void EnsureAllowed(LoadedRelease release, bool signatureRequired)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (signatureRequired && !release.Authenticated)
            throw new ManifestSignatureException(SignatureFailure.Missing,
                "Signatures are required, but this release was not loaded with signature verification "
                + "(load it with ChunkFerryClient.GetReleaseAsync).");
    }
}
