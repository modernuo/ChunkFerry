using PatchSync.CLI.Formats;
using PatchSync.Common.Signing;
using PatchSync.SDK.Client;
using PatchSync.SDK.Net;

namespace PatchSync.CLI.Signing;

/// <summary>Client options from the client commands' trust flags (<c>--trusted-key</c>, <c>--insecure-no-verify</c>).</summary>
public static class CliTrust
{
    /// <summary>
    /// Loads each public key file (PEM <c>PUBLIC KEY</c>, or raw SubjectPublicKeyInfo DER) as a trusted key. Any key makes a
    /// signature required; <paramref name="insecureNoVerify"/> turns the requirement off even with keys (the explicit
    /// development opt-out). With no keys and no flag nothing is verified: the CLI opts out of the SDK's
    /// signature-required default explicitly (and warns <c>trust.unverified</c>). The CLI's format plugins
    /// (<see cref="DefaultFormats"/>) are always registered.
    /// </summary>
    /// <exception cref="ArgumentException">A key file is missing, unreadable, too large, or not an ECDSA P-256 public key; the message names it.</exception>
    public static PatchClientOptions Build(IEnumerable<string> trustedKeyPaths, bool insecureNoVerify, RetryPolicy retry)
    {
        ArgumentNullException.ThrowIfNull(trustedKeyPaths);
        ArgumentNullException.ThrowIfNull(retry);
        var keys = trustedKeyPaths.Select(Load).ToArray();
        return new PatchClientOptions
        {
            TrustedKeys = keys,
            // The SDK requires a signature by default; the CLI requires one exactly when a key is given and not overridden.
            RequireSignature = keys.Length > 0 && !insecureNoVerify,
            Retry = retry,
            Formats = DefaultFormats.Create(),
        };
    }

    private static TrustedKey Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("--trusted-key needs a public key file path.");
        byte[] bytes;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > TrustedKey.MaxPemLength)
                throw new ArgumentException($"Trusted key file '{path}' is over {TrustedKey.MaxPemLength} bytes.");
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException($"Trusted key file '{path}' could not be read: {ex.Message}", ex);
        }

        try
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            return text.Contains("-----BEGIN", StringComparison.Ordinal) ? TrustedKey.FromPem(text) : TrustedKey.FromSpki(bytes);
        }
        catch (ArgumentException ex)
        {
            // TrustedKey's messages never echo the key text.
            throw new ArgumentException($"Trusted key file '{path}' is not an ECDSA P-256 public key (PEM or DER): {ex.Message}", ex);
        }
    }
}
