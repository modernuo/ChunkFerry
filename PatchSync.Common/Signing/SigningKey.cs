using System.Security.Cryptography;

namespace PatchSync.Common.Signing;

/// <summary>
/// A private signing key. Wraps the algorithm-specific key so signing APIs do not expose it (v1: ECDSA P-256).
/// Storage (files, DPAPI, environment) is the caller's job; this type only converts to and from PEM.
/// </summary>
public sealed class SigningKey : IDisposable
{
    private readonly ECDsa _key;

    private SigningKey(ECDsa key)
    {
        _key = key;
        PublicKey = TrustedKey.FromSpki(key.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Algorithm id of signatures made by this key.</summary>
    public string Algorithm => SignatureAlgorithms.EcdsaP256Sha256;

    /// <summary>Key id of the public half.</summary>
    public string KeyId => PublicKey.KeyId;

    /// <summary>The public half, as clients would trust it.</summary>
    public TrustedKey PublicKey { get; }

    /// <summary>Creates a new random key.</summary>
    public static SigningKey Generate() => Wrap(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// Loads an unencrypted private key from PEM (<c>PRIVATE KEY</c> PKCS#8 or <c>EC PRIVATE KEY</c>). Throws
    /// <see cref="ArgumentException"/> when there is no such block or the key is not EC on nistP256.
    /// </summary>
    public static SigningKey FromPem(ReadOnlySpan<char> pem)
    {
        if (pem.Length > TrustedKey.MaxPemLength)
            throw new ArgumentException($"The PEM text is over {TrustedKey.MaxPemLength} characters.", nameof(pem));

        var pkcs8 = PemBlocks.TryDecode(pem, "PRIVATE KEY", out var der);
        if (!pkcs8 && !PemBlocks.TryDecode(pem, "EC PRIVATE KEY", out der))
            throw new ArgumentException("No unencrypted PRIVATE KEY or EC PRIVATE KEY PEM block found.", nameof(pem));

        var ecdsa = ECDsa.Create();
        try
        {
            int read;
            if (pkcs8) ecdsa.ImportPkcs8PrivateKey(der, out read);
            else ecdsa.ImportECPrivateKey(der, out read);
            if (read != der.Length)
                throw new ArgumentException("The private key has trailing bytes.", nameof(pem));
            return Wrap(ecdsa);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            ecdsa.Dispose();
            throw new ArgumentException("The PEM block is not a valid ECDSA private key.", nameof(pem), ex);
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
        }
    }

    /// <summary>
    /// Copies an existing ECDSA private key. The caller keeps ownership of <paramref name="key"/>. Throws
    /// <see cref="ArgumentException"/> unless it is a P-256 key with an exportable private half.
    /// </summary>
    internal static SigningKey FromEcdsa(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        EcdsaP256.ValidateSpki(key.ExportSubjectPublicKeyInfo(), nameof(key));

        ECParameters parameters = default;
        var copy = ECDsa.Create();
        try
        {
            parameters = key.ExportParameters(includePrivateParameters: true);
            copy.ImportParameters(parameters);
            return Wrap(copy);
        }
        catch (CryptographicException ex)
        {
            copy.Dispose();
            throw new ArgumentException("The key has no exportable private half.", nameof(key), ex);
        }
        finally
        {
            if (parameters.D is not null) CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    /// <summary>Signs <paramref name="content"/>; the result is the raw signature for <see cref="Algorithm"/>.</summary>
    public byte[] Sign(ReadOnlySpan<byte> content) => EcdsaP256.Sign(_key, content);

    /// <summary>The private key as unencrypted PKCS#8 PEM. Protect it at rest.</summary>
    public string ExportPrivateKeyPem() => _key.ExportPkcs8PrivateKeyPem();

    /// <summary>The public key as SubjectPublicKeyInfo PEM (<c>PUBLIC KEY</c>).</summary>
    public string ExportPublicKeyPem() => _key.ExportSubjectPublicKeyInfoPem();

    public void Dispose() => _key.Dispose();

    private static SigningKey Wrap(ECDsa key)
    {
        try
        {
            return new SigningKey(key);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}
