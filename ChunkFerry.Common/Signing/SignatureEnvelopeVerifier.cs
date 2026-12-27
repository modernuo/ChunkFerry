using System.Security.Cryptography;

namespace ChunkFerry.Common.Signing;

/// <summary>
/// Checks a <c>.sig</c> envelope against the exact bytes of the signed file (<c>manifest.json.zst</c> or <c>channel.json</c>)
/// and a set of trusted keys.
/// </summary>
public static class SignatureEnvelopeVerifier
{
    /// <summary>
    /// Returns when at least one entry with a supported algorithm and a trusted key id verifies over
    /// <paramref name="content"/>. Otherwise throws <see cref="ManifestSignatureException"/>:
    /// <see cref="SignatureFailure.Malformed"/> for a bad envelope, <see cref="SignatureFailure.NoTrustedSignature"/> when
    /// no entry matches a trusted key, <see cref="SignatureFailure.Invalid"/> when matching entries all fail.
    /// </summary>
    public static void Verify(ReadOnlySpan<byte> content, ReadOnlySpan<byte> envelopeJson, IReadOnlyCollection<TrustedKey> trusted)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        var entries = SignatureEnvelope.Parse(envelopeJson);

        Span<byte> signature = stackalloc byte[EcdsaP256.SignatureSize];
        var candidates = 0;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Alg, SignatureAlgorithms.EcdsaP256Sha256, StringComparison.Ordinal))
                continue;

            foreach (var key in trusted)
            {
                ArgumentNullException.ThrowIfNull(key, nameof(trusted));
                if (!string.Equals(key.Algorithm, entry.Alg, StringComparison.Ordinal)
                    || !string.Equals(key.KeyId, entry.KeyId, StringComparison.Ordinal))
                    continue;

                candidates++;
                if (TryVerify(key, content, entry.Sig, signature))
                    return;
            }
        }

        if (candidates == 0)
            throw new ManifestSignatureException(SignatureFailure.NoTrustedSignature,
                $"None of the {entries.Count} signature(s) is from a trusted key (signed by key id {DescribeKeyIds(entries)}).");
        throw new ManifestSignatureException(SignatureFailure.Invalid,
            "A signature from a trusted key does not match the content (tampered or corrupted).");
    }

    /// <summary>The envelope's key ids for a message. They are untrusted input: anything but a well-formed id prints as "?".</summary>
    private static string DescribeKeyIds(IReadOnlyList<SignatureEntry> entries) =>
        string.Join(", ", entries.Select(e => IsWellFormedKeyId(e.KeyId) ? e.KeyId : "?"));

    internal static bool IsWellFormedKeyId(string id) =>
        id.Length == KeyId.Length && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool TryVerify(TrustedKey key, ReadOnlySpan<byte> content, string sigBase64, Span<byte> buffer)
    {
        // A malformed or wrong-length signature is a failed entry, never an exception.
        if (!Convert.TryFromBase64String(sigBase64, buffer, out var written) || written != EcdsaP256.SignatureSize)
            return false;
        try
        {
            return key.Verify(content, buffer);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }
}
