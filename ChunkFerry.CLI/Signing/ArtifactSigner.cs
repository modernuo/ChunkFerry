using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Signing;

/// <summary>Writes <c>.sig</c> envelopes beside <c>manifest.json.zst</c> and <c>channel.json</c>.</summary>
public static class ArtifactSigner
{
    /// <summary>File names <see cref="SignTree"/> signs.</summary>
    public static readonly string[] SignedFileNames = [ReleaseLayout.ManifestFileName, "channel.json"];

    /// <summary>
    /// Signs the exact bytes of <paramref name="filePath"/> and writes <c>&lt;file&gt;.sig</c> atomically. Without
    /// <paramref name="add"/> the envelope holds one entry per key; with it, existing entries are kept (a repeated key id
    /// is replaced) and a malformed existing envelope is an error. Returns the written path.
    /// </summary>
    public static string SignFile(string filePath, IReadOnlyList<SigningKey> keys, bool add) =>
        SignFile(filePath, keys, add, File.Move);

    internal static string SignFile(string filePath, IReadOnlyList<SigningKey> keys, bool add, Action<string, string, bool> move)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) throw new ArgumentException("At least one signing key is required.", nameof(keys));

        var content = File.ReadAllBytes(filePath);
        var sigPath = filePath + SignatureEnvelope.SignatureSuffix;

        var entries = new List<SignatureEntry>();
        if (add && File.Exists(sigPath))
        {
            try
            {
                entries.AddRange(SignatureEnvelope.Parse(File.ReadAllBytes(sigPath)));
            }
            catch (ManifestSignatureException ex)
            {
                throw new InvalidDataException($"The existing {sigPath} is malformed ({ex.Message}); refusing to overwrite it. Delete it or sign without --add.", ex);
            }
        }

        foreach (var key in keys)
        {
            entries.RemoveAll(e => e.KeyId == key.KeyId);
            entries.Add(EnvelopeSigner.Sign(content, key));
        }

        if (entries.Count > SignatureEnvelope.MaxEntries)
            throw new InvalidOperationException(
                $"{sigPath} would hold {entries.Count} signatures; the limit is {SignatureEnvelope.MaxEntries}. Sign without --add to start over.");

        var envelope = SignatureEnvelope.Serialize(entries);
        // Never hand back a signature that does not verify.
        SignatureEnvelopeVerifier.Verify(content, envelope, keys.Select(k => k.PublicKey).ToArray());

        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sigPath))!, $".{Path.GetFileName(sigPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, envelope);
            move(temp, sigPath, true);
            temp = null;
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return sigPath;
    }

    /// <summary>
    /// Signs <paramref name="content"/> in memory (one entry per key) and returns the envelope, verified against the
    /// keys' public halves. Used for <c>channel.json</c>, whose signed bytes must be exactly the uploaded bytes.
    /// </summary>
    public static byte[] SignBytes(ReadOnlySpan<byte> content, IReadOnlyList<SigningKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) throw new ArgumentException("At least one signing key is required.", nameof(keys));

        var entries = new List<SignatureEntry>(keys.Count);
        foreach (var key in keys)
        {
            entries.RemoveAll(e => e.KeyId == key.KeyId);
            entries.Add(EnvelopeSigner.Sign(content, key));
        }
        var envelope = SignatureEnvelope.Serialize(entries);
        SignatureEnvelopeVerifier.Verify(content, envelope, keys.Select(k => k.PublicKey).ToArray());
        return envelope;
    }

    /// <summary>Signs every <c>manifest.json.zst</c> and <c>channel.json</c> under <paramref name="directory"/>. Returns the <c>.sig</c> paths written.</summary>
    public static IReadOnlyList<string> SignTree(string directory, IReadOnlyList<SigningKey> keys, bool add)
    {
        var written = new List<string>();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (Array.IndexOf(SignedFileNames, Path.GetFileName(file)) >= 0)
                written.Add(SignFile(file, keys, add));
        }
        return written;
    }
}
