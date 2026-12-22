namespace PatchSync.Common.Signing;

/// <summary>
/// A public key the client trusts to sign releases. The algorithm is a property of the key, so callers never handle
/// algorithm-specific types. v1 accepts ECDSA P-256 only (<c>ecdsa-p256-sha256</c>).
/// </summary>
public sealed class TrustedKey
{
    /// <summary>Largest PEM text accepted, in characters.</summary>
    public const int MaxPemLength = 16 * 1024;

    private readonly byte[] _spki;

    private TrustedKey(byte[] spki)
    {
        _spki = spki;
        KeyId = Signing.KeyId.FromSpki(spki);
    }

    /// <summary>Algorithm id this key verifies.</summary>
    public string Algorithm => SignatureAlgorithms.EcdsaP256Sha256;

    /// <summary>Key id (see <see cref="Signing.KeyId"/>).</summary>
    public string KeyId { get; }

    /// <summary>The SubjectPublicKeyInfo DER bytes.</summary>
    public ReadOnlyMemory<byte> Spki => _spki;

    /// <summary>Loads a key from SubjectPublicKeyInfo DER. Throws <see cref="ArgumentException"/> unless it is EC on nistP256.</summary>
    public static TrustedKey FromSpki(ReadOnlySpan<byte> der)
    {
        EcdsaP256.ValidateSpki(der, nameof(der));
        return new TrustedKey(der.ToArray());
    }

    /// <summary>
    /// Loads a key from a PEM text holding exactly one <c>PUBLIC KEY</c> block. Throws <see cref="ArgumentException"/>
    /// when there is no such block, more than one, or the key is not EC on nistP256. Private key PEMs are rejected.
    /// </summary>
    public static TrustedKey FromPem(string pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        if (pem.Length > MaxPemLength)
            throw new ArgumentException($"The PEM text is over {MaxPemLength} characters.", nameof(pem));

        // One file, one key: a second block would be silently ignored, so a trust file meant to hold two keys fails loudly.
        if (PemBlocks.Count(pem, "PUBLIC KEY") > 1)
            throw new ArgumentException("The PEM text holds more than one PUBLIC KEY block; give one key per file.", nameof(pem));
        if (!PemBlocks.TryDecode(pem, "PUBLIC KEY", out var der))
            throw new ArgumentException("No PUBLIC KEY PEM block found.", nameof(pem));
        return FromSpki(der);
    }

    internal bool Verify(ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature) => EcdsaP256.Verify(_spki, content, signature);

    public override string ToString() => $"{Algorithm}:{KeyId}";
}
