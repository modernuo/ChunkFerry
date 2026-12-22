using PatchSync.Common.Signing;
using PatchSync.SDK.Release;

namespace PatchSync.SDK.Signing;

/// <summary>Refuses a release that was not authenticated when signatures are required.</summary>
internal static class ReleaseGuard
{
    /// <exception cref="ManifestSignatureException">
    /// <paramref name="signatureRequired"/> and <paramref name="release"/> was not loaded through an
    /// <see cref="IAuthenticatingManifestVerifier"/> (<see cref="SignatureFailure.Missing"/>).
    /// </exception>
    public static void EnsureAllowed(LoadedRelease release, bool signatureRequired)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (signatureRequired && !release.Authenticated)
            throw new ManifestSignatureException(SignatureFailure.Missing,
                "Signatures are required, but this release was not loaded with signature verification "
                + "(load it with PatchSyncClient.GetReleaseAsync).");
    }
}
