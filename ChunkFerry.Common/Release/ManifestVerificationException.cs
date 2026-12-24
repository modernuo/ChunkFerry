namespace ChunkFerry.Common.Release;

/// <summary>
/// A manifest verifier rejected the release (for example a missing or bad signature). Signature failures throw the
/// derived <c>ChunkFerry.Common.Signing.ManifestSignatureException</c>, which carries the reason.
/// </summary>
public class ManifestVerificationException : Exception
{
    public ManifestVerificationException(string message) : base(message) { }
    public ManifestVerificationException(string message, Exception inner) : base(message, inner) { }
}
