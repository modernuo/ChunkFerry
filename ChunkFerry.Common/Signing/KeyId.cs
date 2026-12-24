using System.Security.Cryptography;

namespace ChunkFerry.Common.Signing;

/// <summary>Key identifiers: the first 16 lowercase hex characters of SHA-256 over the SPKI DER bytes.</summary>
public static class KeyId
{
    /// <summary>Length of a key id in characters.</summary>
    public const int Length = 16;

    public static string FromSpki(ReadOnlySpan<byte> spkiDer)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(spkiDer, hash);
        return Convert.ToHexStringLower(hash[..(Length / 2)]);
    }
}
