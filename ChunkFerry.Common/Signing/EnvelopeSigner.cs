using System.Security.Cryptography;

namespace ChunkFerry.Common.Signing;

/// <summary>
/// Produces envelope entries over the exact bytes of a signed file (<c>manifest.json.zst</c>, <c>channel.json</c>); no
/// canonicalization.
/// </summary>
public static class EnvelopeSigner
{
    /// <summary>Signs <paramref name="content"/> with <paramref name="key"/>.</summary>
    public static SignatureEntry Sign(ReadOnlySpan<byte> content, SigningKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new SignatureEntry(key.Algorithm, key.KeyId, Convert.ToBase64String(key.Sign(content)));
    }

    /// <summary>Signs with an ECDSA key. Throws <see cref="ArgumentException"/> unless it is on nistP256.</summary>
    internal static SignatureEntry Sign(ReadOnlySpan<byte> content, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        var spki = privateKey.ExportSubjectPublicKeyInfo();
        EcdsaP256.ValidateSpki(spki, nameof(privateKey));
        var signature = EcdsaP256.Sign(privateKey, content);
        return new SignatureEntry(SignatureAlgorithms.EcdsaP256Sha256, KeyId.FromSpki(spki), Convert.ToBase64String(signature));
    }

    /// <summary>Key id of an ECDSA key's public half.</summary>
    internal static string KeyIdOf(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return KeyId.FromSpki(key.ExportSubjectPublicKeyInfo());
    }
}
