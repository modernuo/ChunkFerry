using System.Text.Json;

namespace PatchSync.Common.Signing;

/// <summary>One signature in a <c>.sig</c> envelope.</summary>
/// <param name="Alg">Algorithm id, for example <c>ecdsa-p256-sha256</c>.</param>
/// <param name="KeyId">Signer key id (see <see cref="Signing.KeyId"/>).</param>
/// <param name="Sig">Base64 signature over the exact bytes of the signed file.</param>
public sealed record SignatureEntry(string Alg, string KeyId, string Sig);

/// <summary>Algorithm ids used in <see cref="SignatureEntry.Alg"/>.</summary>
internal static class SignatureAlgorithms
{
    /// <summary>ECDSA over NIST P-256 with SHA-256; signature is IEEE P1363 <c>r||s</c> (64 bytes).</summary>
    public const string EcdsaP256Sha256 = "ecdsa-p256-sha256";
}

/// <summary>
/// The <c>.sig</c> envelope: a JSON array of <see cref="SignatureEntry"/>, so signatures from two keys can coexist
/// during key rotation. Entries with unknown algorithms are kept; the verifier skips them.
/// </summary>
public static class SignatureEnvelope
{
    /// <summary>Suffix of the envelope file beside a signed file: <c>manifest.json.sig</c>, <c>channel.json.sig</c>.</summary>
    public const string SignatureSuffix = ".sig";

    /// <summary>Largest envelope accepted or written, in bytes.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>Most entries accepted or written.</summary>
    public const int MaxEntries = 8;

    /// <summary>Serializes an envelope. Throws <see cref="ArgumentException"/> for anything <see cref="Parse"/> would reject.</summary>
    public static byte[] Serialize(IReadOnlyList<SignatureEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count is 0 or > MaxEntries)
            throw new ArgumentException($"A signature envelope holds 1 to {MaxEntries} entries, not {entries.Count}.", nameof(entries));
        var array = new SignatureEntry[entries.Count];
        for (var i = 0; i < array.Length; i++)
        {
            var e = entries[i];
            if (e is null || e.Alg is null || e.KeyId is null || e.Sig is null)
                throw new ArgumentException($"Signature entry {i} is null or has a null field.", nameof(entries));
            array[i] = e;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(array, SigningJsonContext.Default.SignatureEntryArray);
        if (bytes.Length > MaxBytes)
            throw new ArgumentException($"The signature envelope is {bytes.Length} bytes; the limit is {MaxBytes}.", nameof(entries));
        return bytes;
    }

    /// <summary>
    /// Parses an envelope. Throws <see cref="ManifestSignatureException"/> with <see cref="SignatureFailure.Malformed"/>
    /// when the input is over <see cref="MaxBytes"/>, not a JSON array, empty, over <see cref="MaxEntries"/> entries, or
    /// has an entry with a missing or null field. Unknown <c>alg</c> values are not an error.
    /// </summary>
    public static IReadOnlyList<SignatureEntry> Parse(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaxBytes)
            throw Malformed($"The signature file is {json.Length} bytes; the limit is {MaxBytes}.");

        SignatureEntry[]? entries;
        try
        {
            CheckShape(json);
            entries = JsonSerializer.Deserialize(json, SigningJsonContext.Default.SignatureEntryArray);
        }
        catch (JsonException ex)
        {
            throw Malformed("The signature file is not valid JSON.", ex);
        }

        if (entries is null || entries.Length is 0 or > MaxEntries)
            throw Malformed($"The signature file must be a JSON array of 1 to {MaxEntries} entries.");
        foreach (var e in entries)
        {
            if (e is null || e.Alg is null || e.KeyId is null || e.Sig is null)
                throw Malformed("A signature entry is missing alg, keyId or sig.");
        }

        return entries;
    }

    // Checks the top-level shape (an array of 1..MaxEntries objects) before the deserializer allocates anything.
    private static void CheckShape(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw Malformed("The signature file must be a JSON array.");

        var count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw Malformed("Every signature entry must be a JSON object.");
            if (++count > MaxEntries)
                throw Malformed($"The signature file has more than {MaxEntries} entries.");
            reader.Skip();
        }

        if (count == 0)
            throw Malformed("The signature file has no entries.");
    }

    private static ManifestSignatureException Malformed(string message, Exception? inner = null) =>
        inner is null
            ? new ManifestSignatureException(SignatureFailure.Malformed, message)
            : new ManifestSignatureException(SignatureFailure.Malformed, message, inner);
}
