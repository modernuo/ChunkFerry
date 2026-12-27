using System.Buffers.Binary;
using System.Security.Cryptography;
using ChunkFerry.Common.Hashing;

namespace ChunkFerry.Common.Release;

/// <summary>
/// A release's manifest and chunk table in one block of bytes, laid out so that two releases of the same game differ in
/// few places. Update packs carry the difference between two snapshots, and the client keeps the installed release's.
/// </summary>
/// <remarks>
/// Little-endian. <c>"CFRS"</c>, version u16, zero u16, manifest JSON length u32, the exact decompressed bytes of
/// <c>manifest.json.zst</c>, then the chunk table as columns: chunk, file and reference counts (u32 each); every
/// SHA-256; every length (u32); every compressed length (u32); every bundle step (varint, 0 = same bundle as the chunk
/// before); every frame gap (varint, 0 = directly after the frame before, or at the start of a new bundle); then per file
/// a reference count and its references (varints; 0 = the next chunk not referenced yet, <c>n</c> = the chunk <c>n</c>
/// places before that one).
/// </remarks>
public static class ReleaseSnapshot
{
    /// <summary>Largest snapshot accepted, decompressed.</summary>
    public const int MaxSize = 768 * 1024 * 1024;

    private const ushort FormatVersion = 1;
    private const int HeaderSize = 12;
    private const int CountsSize = 12;
    private const int FixedPerChunk = 32 + 4 + 4;
    private static readonly byte[] Magic = "CFRS"u8.ToArray();

    /// <summary>
    /// The snapshot of a release, or null when the table cannot be expressed (chunks not in bundle order, not numbered
    /// by first use, or transformed) or is too large. Releases of <c>ReleaseBuilder</c> always can.
    /// </summary>
    /// <param name="manifestJson">The decompressed bytes of <c>manifest.json.zst</c>.</param>
    public static byte[]? TryEncode(ReadOnlySpan<byte> manifestJson, ChunkTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var chunks = table.Chunks;
        long references = 0;
        for (var f = 0; f < table.FileCount; f++) references += table.GetFileChunks(f).Length;
        // Varints of the tail are at most 5 (references, bundle) and 10 (gap) bytes; the check bounds the common case.
        if (HeaderSize + CountsSize + manifestJson.Length + (long)chunks.Count * (FixedPerChunk + 2) + references > MaxSize) return null;

        var fixedSize = HeaderSize + manifestJson.Length + CountsSize + chunks.Count * FixedPerChunk;
        var output = new MemoryStream(fixedSize + chunks.Count * 2 + (int)references);
        output.SetLength(fixedSize);
        var head = output.GetBuffer().AsSpan(0, fixedSize);
        head.Clear();
        Magic.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head[4..], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(head[8..], (uint)manifestJson.Length);
        manifestJson.CopyTo(head[HeaderSize..]);
        var counts = head[(HeaderSize + manifestJson.Length)..];
        BinaryPrimitives.WriteUInt32LittleEndian(counts, (uint)chunks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(counts[4..], (uint)table.FileCount);
        BinaryPrimitives.WriteUInt32LittleEndian(counts[8..], checked((uint)references));
        var hashes = counts[CountsSize..];
        var lengths = hashes[(chunks.Count * 32)..];
        var compressed = lengths[(chunks.Count * 4)..];
        for (var i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            if (c.Transform != 0) return null;
            c.Hash.CopyTo(hashes[(i * 32)..]);
            BinaryPrimitives.WriteInt32LittleEndian(lengths[(i * 4)..], c.Length);
            BinaryPrimitives.WriteInt32LittleEndian(compressed[(i * 4)..], c.CompressedLength);
        }

        output.Position = fixedSize;
        var bundle = 0;
        foreach (var c in chunks)
        {
            if (c.Bundle < bundle) return null;
            Varint.Write(output, (ulong)(c.Bundle - bundle));
            bundle = c.Bundle;
        }
        bundle = 0;
        long expected = 0;
        foreach (var c in chunks)
        {
            if (c.Bundle != bundle) (bundle, expected) = (c.Bundle, 0);
            if (c.Offset < expected) return null;
            Varint.Write(output, (ulong)(c.Offset - expected));
            expected = c.Offset + c.CompressedLength;
        }
        var next = 0;
        for (var f = 0; f < table.FileCount; f++)
        {
            var refs = table.GetFileChunks(f);
            Varint.Write(output, (ulong)refs.Length);
            foreach (var r in refs)
            {
                if (r > next) return null;
                Varint.Write(output, (ulong)(next - r));
                if (r == next) next++;
            }
        }
        return output.Length > MaxSize ? null : output.ToArray();
    }

    /// <summary>
    /// Reads a snapshot. The result is not validated: call
    /// <see cref="ReleaseValidator.Validate(ReleaseManifest, ChunkTable)"/>.
    /// </summary>
    /// <exception cref="InvalidReleaseException">The data is malformed.</exception>
    public static (ReleaseManifest Manifest, ChunkTable Table) Decode(ReadOnlySpan<byte> snapshot)
    {
        var table = DecodeTable(snapshot);
        return (ReleaseMetadata.ParseManifest(ManifestJson(snapshot)), table);
    }

    /// <summary>Only the chunk table of <see cref="Decode"/>.</summary>
    internal static ChunkTable DecodeTable(ReadOnlySpan<byte> snapshot)
    {
        var json = ManifestJson(snapshot);
        var data = snapshot[(HeaderSize + json.Length)..];
        if (data.Length < CountsSize) throw Malformed("counts");
        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var refCount = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        data = data[CountsSize..];
        // Every chunk takes its fixed columns and two varints, every file and reference at least a byte: this bounds each
        // allocation by the bytes present.
        if ((ulong)chunkCount * (FixedPerChunk + 2) + fileCount + refCount > (ulong)data.Length) throw Malformed("size");

        var n = (int)chunkCount;
        var hashes = data;
        var lengths = data[(n * 32)..];
        var compressed = lengths[(n * 4)..];
        var tail = compressed[(n * 4)..];
        var bundles = new int[n];
        long bundle = 0;
        for (var i = 0; i < n; i++)
        {
            bundle += (long)Varint.Read(ref tail, int.MaxValue);
            if (bundle > int.MaxValue) throw Malformed("bundle");
            bundles[i] = (int)bundle;
        }
        var chunks = new ChunkRecord[n];
        long expected = 0;
        for (var i = 0; i < n; i++)
        {
            if (i == 0 || bundles[i] != bundles[i - 1]) expected = 0;
            var offset = expected + (long)Varint.Read(ref tail, long.MaxValue / 4);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengths[(i * 4)..]);
            var stored = BinaryPrimitives.ReadInt32LittleEndian(compressed[(i * 4)..]);
            if (length < 0 || stored < 0 || offset > long.MaxValue / 2) throw Malformed("chunk");
            chunks[i] = new ChunkRecord(new Hash256(hashes.Slice(i * 32, 32)), bundles[i], offset, stored, length, 0);
            expected = offset + stored;
        }

        var refs = new int[refCount];
        var starts = new int[fileCount + 1];
        var at = 0;
        var next = 0;
        for (var f = 0; f < (int)fileCount; f++)
        {
            starts[f] = at;
            var count = (int)Varint.Read(ref tail, refCount - (uint)at);
            for (var k = 0; k < count; k++)
            {
                var r = next - (int)Varint.Read(ref tail, (ulong)next);
                if (r == next && ++next > n) throw Malformed("reference");
                refs[at++] = r;
            }
        }
        starts[fileCount] = at;
        if (at != refs.Length || !tail.IsEmpty) throw Malformed("end");
        return new ChunkTable(chunks, refs, starts);
    }

    /// <summary>The manifest JSON inside <paramref name="snapshot"/>.</summary>
    /// <exception cref="InvalidReleaseException">The data is malformed.</exception>
    public static ReadOnlySpan<byte> ManifestJson(ReadOnlySpan<byte> snapshot)
    {
        if (snapshot.Length < HeaderSize || !snapshot[..4].SequenceEqual(Magic)
            || BinaryPrimitives.ReadUInt16LittleEndian(snapshot[4..]) != FormatVersion
            || BinaryPrimitives.ReadUInt16LittleEndian(snapshot[6..]) != 0)
            throw Malformed("header");
        var length = BinaryPrimitives.ReadUInt32LittleEndian(snapshot[8..]);
        if (length > ReleaseMetadata.MaxManifestSize || length > snapshot.Length - HeaderSize) throw Malformed("manifest");
        return snapshot.Slice(HeaderSize, (int)length);
    }

    /// <summary>Lowercase hex SHA-256 of a snapshot, as <c>channel.json</c> records it.</summary>
    public static string Sha256(ReadOnlySpan<byte> snapshot) => Convert.ToHexStringLower(SHA256.HashData(snapshot));

    /// <summary>A snapshot as one zstd frame, compressed fast: clients keep it on disk.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> snapshot) => ReleaseMetadata.Compress(snapshot, level: 3);

    /// <summary>Reads what <see cref="Compress"/> made.</summary>
    /// <exception cref="InvalidReleaseException">Not one complete zstd frame, or over <see cref="MaxSize"/>.</exception>
    public static byte[] Decompress(ReadOnlySpan<byte> file) => ReleaseMetadata.Decompress(file, MaxSize, "The saved release");

    private static InvalidReleaseException Malformed(string where) => new($"The release snapshot is malformed ({where}).");
}
