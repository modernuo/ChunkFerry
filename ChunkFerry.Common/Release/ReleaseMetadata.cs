using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ChunkFerry.Common.Release;

/// <summary>
/// Encodes and decodes a release's metadata files, <c>manifest.json.zst</c> and <c>chunks.bin.zst</c>: each is one zstd
/// frame. Signatures and pinned hashes cover the compressed bytes, so a reader checks them before decompressing.
/// </summary>
public static class ReleaseMetadata
{
    /// <summary>Limit for <c>manifest.json.zst</c>, both as stored and decompressed.</summary>
    public const long MaxManifestSize = 64L * 1024 * 1024;

    private const int CompressionLevel = 19;

    // 8 MiB, the largest window level 19 uses; bounds the decoder's memory for hostile input.
    private const int WindowLog2 = 23;

    /// <summary>The bytes of <c>manifest.json.zst</c>. Does not validate the manifest.</summary>
    /// <exception cref="InvalidReleaseException">Over <see cref="MaxManifestSize"/>, so clients would refuse it.</exception>
    public static byte[] EncodeManifest(ReleaseManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, ReleaseManifestJson.TypeInfo);
        if (json.Length > MaxManifestSize)
            throw new InvalidReleaseException($"{ReleaseLayout.ManifestFileName} would hold {json.Length} bytes for "
                + $"{manifest.Files.Count} files, over the limit of {MaxManifestSize}. Pack small files into fewer larger ones.");
        return Compress(json);
    }

    /// <summary>
    /// Reads <c>manifest.json.zst</c>. The result is not validated: call <see cref="ReleaseValidator.Validate(ReleaseManifest)"/>.
    /// </summary>
    /// <exception cref="InvalidReleaseException">Not one complete zstd frame, over the size limit, or not a manifest.</exception>
    public static ReleaseManifest DecodeManifest(ReadOnlySpan<byte> file)
    {
        return ParseManifest(DecodeManifestJson(file));
    }

    /// <summary>The JSON inside <c>manifest.json.zst</c>.</summary>
    /// <exception cref="InvalidReleaseException">Not one complete zstd frame, or over the size limit.</exception>
    public static byte[] DecodeManifestJson(ReadOnlySpan<byte> file) =>
        Decompress(file, MaxManifestSize, ReleaseLayout.ManifestFileName);

    /// <summary>
    /// Refuses a manifest made for a newer client. Reads only the fields every format version keeps, so call it before
    /// <see cref="ParseManifest"/>, on bytes whose signature was checked. Any other problem is left to the full parse.
    /// </summary>
    /// <exception cref="ClientTooOldException">A newer <c>schemaVersion</c>, or <c>requires</c> names an unknown feature.</exception>
    /// <exception cref="InvalidReleaseException">Not a JSON object with a numeric <c>schemaVersion</c>.</exception>
    public static void EnsureSupported(ReadOnlySpan<byte> json)
    {
        ReleaseManifestHeader? header;
        try
        {
            header = JsonSerializer.Deserialize(json, ReleaseManifestJsonContext.Default.ReleaseManifestHeader);
        }
        catch (JsonException ex)
        {
            throw new InvalidReleaseException($"{ReleaseLayout.ManifestFileName} is not valid: {ex.Message}");
        }
        if (header is null) return;

        var version = header.Version.ValueKind == JsonValueKind.String && header.Version.GetString() is { } v
                      && ReleaseValidator.IsValidVersion(v) ? v : "(unknown)";
        if (header.SchemaVersion > ReleaseManifest.CurrentSchemaVersion) throw new ClientTooOldException(version, []);

        if (header.Requires.ValueKind != JsonValueKind.Array || header.Requires.GetArrayLength() > ReleaseFeatures.MaxCount) return;
        var names = new List<string>();
        foreach (var item in header.Requires.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return;
            names.Add(item.GetString()!);
        }
        if (ReleaseFeatures.IsValid(names) && ReleaseFeatures.Missing(names) is { Count: > 0 } missing)
            throw new ClientTooOldException(version, missing);
    }

    /// <summary>Reads manifest JSON; the result is not validated.</summary>
    /// <exception cref="InvalidReleaseException">Not a manifest.</exception>
    public static ReleaseManifest ParseManifest(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, ReleaseManifestJson.TypeInfo)
                ?? throw new InvalidReleaseException($"{ReleaseLayout.ManifestFileName} is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidReleaseException($"{ReleaseLayout.ManifestFileName} is not valid: {ex.Message}");
        }
    }

    /// <summary>The bytes of <c>chunks.bin.zst</c> and the reference that pins them in the manifest.</summary>
    public static (byte[] File, ChunkTableRef Pin) EncodeChunkTable(IReadOnlyList<ChunkRecord> chunks, IReadOnlyList<int[]> fileChunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(fileChunks);
        using var raw = new MemoryStream();
        ChunkTableFormat.Write(raw, chunks, fileChunks);
        var file = Compress(raw.GetBuffer().AsSpan(0, (int)raw.Length));
        return (file, new ChunkTableRef(ReleaseLayout.ChunkTableFileName, file.Length,
            Convert.ToHexStringLower(SHA256.HashData(file)), chunks.Count, raw.Length));
    }

    /// <summary>
    /// Reads <c>chunks.bin.zst</c>. The caller has already checked <paramref name="file"/> against the size and SHA-256 of
    /// <paramref name="pin"/>, and <paramref name="pin"/> comes from a validated manifest.
    /// </summary>
    /// <exception cref="InvalidReleaseException">The data is malformed or does not match <paramref name="pin"/>.</exception>
    public static ChunkTable DecodeChunkTable(ReadOnlySpan<byte> file, ChunkTableRef pin, int expectedFileCount)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var raw = Decompress(file, pin.RawSize, ReleaseLayout.ChunkTableFileName);
        if (raw.Length != pin.RawSize)
            throw new InvalidReleaseException(
                $"{ReleaseLayout.ChunkTableFileName} decompresses to {raw.Length} bytes, expected {pin.RawSize}.");
        return ChunkTableFormat.Read(raw, pin.ChunkCount, expectedFileCount);
    }

    internal static byte[] Compress(ReadOnlySpan<byte> raw, int level = CompressionLevel)
    {
        var buffer = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
        if (!ZstandardEncoder.TryCompress(raw, buffer, out var written, level, WindowLog2))
            throw new InvalidOperationException("zstd compression failed.");
        return buffer.AsSpan(0, written).ToArray();
    }

    /// <summary>
    /// Decompresses exactly one zstd frame of at most <paramref name="maxLength"/> bytes. Memory grows with the bytes
    /// produced, never with what the frame claims.
    /// </summary>
    internal static byte[] Decompress(ReadOnlySpan<byte> file, long maxLength, string name)
    {
        // One byte over the limit, so "too long" is seen as output rather than guessed from the decoder's status.
        var limit = (int)Math.Min(maxLength + 1, Array.MaxLength);
        var output = new byte[Math.Min(limit, Math.Max(64 * 1024, (int)Math.Min(file.Length * 4L, 1 << 20)))];
        var length = 0;
        using var decoder = new ZstandardDecoder(WindowLog2);
        while (true)
        {
            OperationStatus status;
            int consumed, written;
            try
            {
                status = decoder.Decompress(file, output.AsSpan(length), out consumed, out written);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                throw new InvalidReleaseException($"{name} is not a valid zstd file: {ex.Message}");
            }
            file = file[consumed..];
            length += written;
            if (length > maxLength) throw new InvalidReleaseException($"{name} exceeds the {maxLength}-byte limit when decompressed.");
            switch (status)
            {
                case OperationStatus.Done when file.IsEmpty:
                    return output.AsSpan(0, length).ToArray();
                case OperationStatus.Done:
                    throw new InvalidReleaseException($"{name} has {file.Length} trailing bytes.");
                case OperationStatus.DestinationTooSmall when output.Length < limit:
                    Array.Resize(ref output, (int)Math.Min(limit, output.Length * 2L));
                    break;
                case OperationStatus.NeedMoreData:
                    throw new InvalidReleaseException($"{name} is truncated.");
                default:
                    throw new InvalidReleaseException($"{name} is not a valid zstd file.");
            }
        }
    }
}
