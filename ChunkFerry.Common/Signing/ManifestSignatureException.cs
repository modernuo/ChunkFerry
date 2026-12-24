using ChunkFerry.Common.Release;

namespace ChunkFerry.Common.Signing;

/// <summary>Why a signed artifact (<c>manifest.json.zst</c>, <c>channel.json</c>) was rejected.</summary>
public enum SignatureFailure
{
    /// <summary>The signature file does not exist.</summary>
    Missing,

    /// <summary>The signature file is not a valid envelope (bad JSON, wrong shape, or over a limit).</summary>
    Malformed,

    /// <summary>No envelope entry uses a supported algorithm and a trusted key.</summary>
    NoTrustedSignature,

    /// <summary>Entries from trusted keys exist, but none verifies over the content.</summary>
    Invalid,
}

/// <summary>A signature check failed. <see cref="Reason"/> says why.</summary>
public sealed class ManifestSignatureException : ManifestVerificationException
{
    public ManifestSignatureException(SignatureFailure reason, string message) : base(message) => Reason = reason;

    public ManifestSignatureException(SignatureFailure reason, string message, Exception inner) : base(message, inner) =>
        Reason = reason;

    public SignatureFailure Reason { get; }

    /// <summary>Provider-relative path of the signed file (not its <c>.sig</c>), when known.</summary>
    public string? SignedPath { get; init; }
}
