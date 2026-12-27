using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.SDK.Signing;

/// <summary>Verifies <c>manifest.json.zst</c> against the <c>manifest.json.zst.sig</c> envelope beside it and a set of trusted keys.</summary>
public sealed class SignatureManifestVerifier : IAuthenticatingManifestVerifier
{
    private readonly TrustedKey[] _trusted;

    /// <exception cref="ArgumentException"><paramref name="trusted"/> is empty or holds a null key.</exception>
    public SignatureManifestVerifier(IReadOnlyCollection<TrustedKey> trusted)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        if (trusted.Count == 0)
            throw new ArgumentException("Signature verification needs at least one trusted key.", nameof(trusted));
        if (trusted.Any(k => k is null))
            throw new ArgumentException("A trusted key is null.", nameof(trusted));
        _trusted = [.. trusted];
    }

    /// <summary>The keys this verifier trusts.</summary>
    public IReadOnlyList<TrustedKey> TrustedKeys => _trusted;

    /// <summary>Whether this verifier trusts every key <paramref name="other"/> does, so it accepts whatever that one accepted.</summary>
    internal bool Covers(SignatureManifestVerifier other) =>
        ReferenceEquals(this, other) || other._trusted.All(k => _trusted.Any(t => t.Spki.Span.SequenceEqual(k.Spki.Span)));

    /// <exception cref="ManifestSignatureException">The signature is missing, malformed, untrusted or invalid.</exception>
    public async ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        await VerifyFileAsync(context.Storage, context.ManifestPath, context.ManifestBytes, ct).ConfigureAwait(false);
    }

    // Reads at most MaxBytes + 1 of the .sig. Not found (404/403) is Missing; other storage errors propagate so they
    // can be retried.
    internal async Task VerifyFileAsync(IStorageProvider storage, string path, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var sigPath = path + SignatureEnvelope.SignatureSuffix;
        byte[] envelope;
        try
        {
            envelope = await CappedRead.ReadAsync(storage, sigPath, SignatureEnvelope.MaxBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (CappedRead.IsNotFound(ex))
        {
            throw new ManifestSignatureException(SignatureFailure.Missing,
                $"{sigPath} was not found: the release is not signed.", ex) { SignedPath = path };
        }

        try
        {
            // An over-cap envelope is cap + 1 bytes here; Parse reports it as Malformed.
            SignatureEnvelopeVerifier.Verify(content.Span, envelope, _trusted);
        }
        catch (ManifestSignatureException ex) when (ex.SignedPath is null)
        {
            throw new ManifestSignatureException(ex.Reason, $"{path}: {ex.Message}", ex) { SignedPath = path };
        }
    }
}
