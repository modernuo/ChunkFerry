using System.Buffers.Binary;
using ChunkFerry.Common.Hashing;

namespace ChunkFerry.Common.Release;

/// <summary>Reads and writes the binary <c>chunks.bin</c>.</summary>
/// <remarks>
/// Little-endian. Header (24 bytes): <c>"CFCT"</c>, version u16 at 4, chunk count u32 at 8, file count u32 at 12,
/// total refs u32 at 16. Then 56-byte records: SHA-256, bundle u32, offset u64, compressed length u32, length u32,
/// transform u8. Then per file: ref count u32 followed by that many chunk indices (u32).
/// </remarks>
public static class ChunkTableFormat
{
    public const int RecordSize = 56;
    private const int HeaderSize = 24;
    private const ushort FormatVersion = 1;
    private static readonly byte[] Magic = "CFCT"u8.ToArray();

    public static void Write(Stream output, IReadOnlyList<ChunkRecord> chunks, IReadOnlyList<int[]> fileChunks)
    {
        long totalRefs = 0;
        foreach (var f in fileChunks) totalRefs += f.Length;
        if (totalRefs > uint.MaxValue) throw new ArgumentException("Too many chunk references.", nameof(fileChunks));

        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], (uint)chunks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], (uint)fileChunks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)totalRefs);
        output.Write(header);

        Span<byte> rec = stackalloc byte[RecordSize];
        foreach (var c in chunks)
        {
            rec.Clear();
            c.Hash.CopyTo(rec);
            BinaryPrimitives.WriteUInt32LittleEndian(rec[32..], checked((uint)c.Bundle));
            BinaryPrimitives.WriteUInt64LittleEndian(rec[36..], checked((ulong)c.Offset));
            BinaryPrimitives.WriteUInt32LittleEndian(rec[44..], checked((uint)c.CompressedLength));
            BinaryPrimitives.WriteUInt32LittleEndian(rec[48..], checked((uint)c.Length));
            rec[52] = c.Transform;
            output.Write(rec);
        }

        Span<byte> word = stackalloc byte[4];
        foreach (var f in fileChunks)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)f.Length);
            output.Write(word);
            foreach (var r in f)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(word, checked((uint)r));
                output.Write(word);
            }
        }
    }

    /// <exception cref="InvalidReleaseException">The data is malformed or inconsistent with the expected counts.</exception>
    public static ChunkTable Read(ReadOnlySpan<byte> data, int expectedChunkCount, int expectedFileCount)
    {
        if (data.Length < HeaderSize) throw new InvalidReleaseException("chunks.bin is truncated (header).");
        if (!data[..4].SequenceEqual(Magic)) throw new InvalidReleaseException("chunks.bin has a bad magic.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != FormatVersion)
            throw new InvalidReleaseException("Unsupported chunks.bin version.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) != 0)
            throw new InvalidReleaseException("chunks.bin has non-zero flags.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[20..]) != 0)
            throw new InvalidReleaseException("chunks.bin has a non-zero reserved field.");

        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        var fileCount = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        var totalRefs = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        if (chunkCount != (uint)expectedChunkCount || expectedChunkCount < 0)
            throw new InvalidReleaseException($"chunks.bin chunk count {chunkCount} does not match manifest ({expectedChunkCount}).");
        if (fileCount != (uint)expectedFileCount || expectedFileCount < 0)
            throw new InvalidReleaseException($"chunks.bin file count {fileCount} does not match manifest ({expectedFileCount}).");

        // Bound every allocation by the bytes actually present.
        var remaining = (long)data.Length - HeaderSize;
        var recordBytes = (long)chunkCount * RecordSize;
        if (recordBytes > remaining) throw new InvalidReleaseException("chunks.bin is truncated (chunk records).");
        remaining -= recordBytes;
        if ((long)fileCount * 4 > remaining || totalRefs > (remaining - (long)fileCount * 4) / 4)
            throw new InvalidReleaseException("chunks.bin is truncated (file lists).");

        var chunks = new ChunkRecord[chunkCount];
        var pos = HeaderSize;
        for (var i = 0; i < chunks.Length; i++, pos += RecordSize)
        {
            var rec = data.Slice(pos, RecordSize);
            if (rec[53] != 0 || rec[54] != 0 || rec[55] != 0)
                throw new InvalidReleaseException($"chunks.bin record {i} has non-zero reserved bytes.");
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(rec[36..]);
            var bundle = BinaryPrimitives.ReadUInt32LittleEndian(rec[32..]);
            var compressed = BinaryPrimitives.ReadUInt32LittleEndian(rec[44..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(rec[48..]);
            if (bundle > int.MaxValue || offset > long.MaxValue || compressed > int.MaxValue || length > int.MaxValue)
                throw new InvalidReleaseException($"chunks.bin record {i} has an out-of-range field.");
            chunks[i] = new ChunkRecord(new Hash256(rec[..32]), (int)bundle, (long)offset, (int)compressed, (int)length, rec[52]);
        }

        var refs = new int[totalRefs];
        var starts = new int[fileCount + 1];
        var refPos = 0;
        for (var f = 0; f < fileCount; f++)
        {
            if (data.Length - pos < 4) throw new InvalidReleaseException("chunks.bin is truncated (file list).");
            var count = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
            pos += 4;
            if (count > totalRefs - (uint)refPos || (long)count * 4 > data.Length - pos)
                throw new InvalidReleaseException("chunks.bin is truncated or inconsistent (file list).");
            starts[f] = refPos;
            for (var k = 0; k < count; k++, pos += 4)
            {
                var r = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
                if (r >= chunkCount) throw new InvalidReleaseException($"chunks.bin file {f} references chunk {r} out of range.");
                refs[refPos++] = (int)r;
            }
        }
        starts[fileCount] = refPos;

        if (refPos != totalRefs) throw new InvalidReleaseException("chunks.bin reference total does not match header.");
        if (pos != data.Length) throw new InvalidReleaseException("chunks.bin has trailing bytes.");
        return new ChunkTable(chunks, refs, starts);
    }
}
