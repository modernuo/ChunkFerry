using ChunkFerry.CLI.Formats;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Net;

namespace ChunkFerry.CLI.Signing;

/// <summary>Client options from the client commands' trust flags (<c>--trusted-key</c>, <c>--allow-unsigned</c>, <c>--channel-id</c>).</summary>
public static class CliTrust
{
    /// <summary>
    /// Loads each public key file (PEM <c>PUBLIC KEY</c>, or raw SubjectPublicKeyInfo DER) as a trusted key and requires a
    /// signature. <paramref name="allowUnsigned"/> is the explicit development opt-out: nothing is verified, even with
    /// keys. Callers refuse the case of no key and no opt-out before calling. The CLI's format plugins
    /// (<see cref="DefaultFormats"/>) are always registered.
    /// </summary>
    /// <exception cref="ArgumentException">A key file is missing, unreadable, too large, or not an ECDSA P-256 public key; the message names it.</exception>
    public static PatchClientOptions Build(IEnumerable<string> trustedKeyPaths, bool allowUnsigned, RetryPolicy retry,
        string? expectedChannelId = null)
    {
        ArgumentNullException.ThrowIfNull(trustedKeyPaths);
        ArgumentNullException.ThrowIfNull(retry);
        var keys = trustedKeyPaths.Select(Load).ToArray();
        return new PatchClientOptions
        {
            TrustedKeys = keys,
            RequireSignature = !allowUnsigned,
            Retry = retry,
            Formats = DefaultFormats.Create(),
            ExpectedChannelId = expectedChannelId,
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
