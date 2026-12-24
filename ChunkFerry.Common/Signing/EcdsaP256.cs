using System.Security.Cryptography;

namespace ChunkFerry.Common.Signing;

/// <summary>ECDSA P-256 / SHA-256 details shared by <see cref="TrustedKey"/>, <see cref="SigningKey"/> and the signer.</summary>
internal static class EcdsaP256
{
    /// <summary>Size of an IEEE P1363 <c>r||s</c> signature.</summary>
    public const int SignatureSize = 64;

    // DER SubjectPublicKeyInfo for id-ecPublicKey on prime256v1 with an uncompressed point: this 27-byte header, then X||Y.
    private static ReadOnlySpan<byte> SpkiHeader =>
    [
        0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01, 0x06, 0x08, 0x2A,
        0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
    ];

    private const int SpkiSize = 91;

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="spki"/> is a valid P-256 public key SPKI.</summary>
    public static void ValidateSpki(ReadOnlySpan<byte> spki, string paramName)
    {
        if (spki.Length != SpkiSize || !spki.StartsWith(SpkiHeader))
            throw new ArgumentException("The key is not an ECDSA P-256 public key (SubjectPublicKeyInfo).", paramName);

        // The header pins the curve; importing checks the point is on it.
        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length)
                throw new ArgumentException("The public key has trailing bytes.", paramName);
        }
        // Windows CNG reports a point that is not on the curve as PlatformNotSupportedException.
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            throw new ArgumentException("The key is not a valid ECDSA P-256 public key.", paramName, ex);
        }
    }

    public static byte[] Sign(ECDsa key, ReadOnlySpan<byte> content) =>
        key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
        return ecdsa.VerifyData(content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
