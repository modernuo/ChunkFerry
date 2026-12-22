using PatchSync.Common.Signing;
using PatchSync.Common.Storage;
using PatchSync.SDK.Release;
using PatchSync.SDK.Storage;

namespace PatchSync.SDK.Signing;

/// <summary>
/// Verifies <c>manifest.json</c> against the <c>manifest.json.sig</c> envelope beside it and a set of trusted keys. The
/// algorithm is chosen per envelope entry (<see cref="SignatureEnvelopeVerifier"/>), so this class is not tied to one.
/// </summary>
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

    /// <exception cref="ManifestSignatureException">The signature is missing, malformed, untrusted or invalid.</exception>
    public async ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        await VerifyFileAsync(context.Storage, context.ManifestPath, context.ManifestBytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches <paramref name="path"/> + <see cref="SignatureEnvelope.SignatureSuffix"/> (at most <see cref="SignatureEnvelope.MaxBytes"/>
    /// + 1 bytes are read) and checks it over <paramref name="content"/>. A not-found answer (HTTP 404/403, missing
    /// file) is <see cref="SignatureFailure.Missing"/>; other storage errors propagate unchanged so they can be retried.
    /// </summary>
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
