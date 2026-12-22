using System.Buffers;
using System.Buffers.Binary;

namespace PatchSync.Formats.UoPack;

/// <summary>
/// The frame table of a chunked file (pack-format.md, "Compression", Kind 3; Kind 2 shares the layout): at offset 16,
/// <c>chunkBytes u32, logicalBytes u64, chunkCount u32, compressedSize u32[chunkCount]</c>, then the frames back to
/// back from <see cref="FramesStart"/>. Frame <c>i</c> decodes to logical bytes
/// <c>[i × chunkBytes, (i + 1) × chunkBytes)</c>.
/// </summary>
/// <param name="ChunkBytes">Uncompressed chunk size; the last chunk may be shorter.</param>
/// <param name="LogicalBytes">Uncompressed payload size.</param>
/// <param name="ChunkCount"><c>ceil(LogicalBytes / ChunkBytes)</c>.</param>
/// <param name="FramesStart">File offset of frame 0: <c>32 + 4 × ChunkCount</c>.</param>
/// <param name="FrameOffsets">File offset of each frame (prefix sums of <paramref name="FrameSizes"/>).</param>
/// <param name="FrameSizes">Stored size of each frame, at least 1.</param>
internal sealed record ChunkedFileTable(
    uint ChunkBytes, ulong LogicalBytes, uint ChunkCount, long FramesStart, long[] FrameOffsets, uint[] FrameSizes)
{
    /// <summary>Offset of the table fields: right after the <see cref="PackFileHeader"/>.</summary>
    public const int TableOffset = PackFileHeader.Size;

    /// <summary>Offset of <c>compressedSize[0]</c>.</summary>
    public const int SizesOffset = 32;

    /// <summary>Largest <see cref="ChunkBytes"/> (2^30).</summary>
    public const uint MaxChunkBytes = 1u << 30;

    /// <summary><see cref="LogicalBytes"/> must be below this (2^31).</summary>
    public const ulong LogicalBytesLimit = 1ul << 31;

    private const int SizesPerRead = 16 * 1024;

    /// <summary>
    /// Reads the table of <paramref name="file"/> (readable and seekable; repositioned). The file header is not checked.
    /// Returns false with a reason when a field is out of bounds or the frames do not fit in the file; never throws for
    /// data reasons. Bytes after the last frame are allowed (the plugin chunks them as a gap).
    /// </summary>
    /// <remarks>
    /// Every bound is checked before it is used: the size table must fit in the file before it is allocated (so memory
    /// is at most the table's own length), and the running frame total is checked against the file length while the
    /// table is read, so a crafted table cannot make the reader do more than one pass over its own bytes.
    /// </remarks>
    public static bool TryRead(Stream file, out ChunkedFileTable? table, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanRead || !file.CanSeek)
            throw new ArgumentException("The file stream must be readable and seekable.", nameof(file));
        table = null;
        try
        {
            reason = Read(file, out table);
        }
        catch (EndOfStreamException)
        {
            // The file shrank while being read.
            reason = "The file ended inside the frame table.";
        }
        if (reason is not null) table = null;
        return reason is null;
    }

    private static string? Read(Stream file, out ChunkedFileTable? table)
    {
        table = null;
        var length = file.Length;
        if (length < SizesOffset)
            return $"The file ({length} bytes) is shorter than the {SizesOffset}-byte chunked header.";

        Span<byte> fields = stackalloc byte[SizesOffset - TableOffset];
        file.Position = TableOffset;
        file.ReadExactly(fields);
        var chunkBytes = BinaryPrimitives.ReadUInt32LittleEndian(fields);
        var logicalBytes = BinaryPrimitives.ReadUInt64LittleEndian(fields[4..]);
        var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(fields[12..]);

        if (chunkBytes is 0 or > MaxChunkBytes)
            return $"chunkBytes {chunkBytes} is outside 1..2^30.";
        if (logicalBytes >= LogicalBytesLimit)
            return $"logicalBytes {logicalBytes} is not below 2^31.";
        // Both operands are below 2^31, so the sum cannot overflow.
        var expected = (logicalBytes + chunkBytes - 1) / chunkBytes;
        if (chunkCount != expected)
            return $"chunkCount {chunkCount} is not ceil({logicalBytes} / {chunkBytes}) = {expected}.";

        // chunkCount < 2^31, so the table end fits in a long.
        var framesStart = SizesOffset + 4L * chunkCount;
        if (framesStart > length)
            return $"The size table ({chunkCount} entries) ends at {framesStart}, past the file ({length} bytes).";

        var count = (int)chunkCount;
        var sizes = new uint[count];
        var budget = length - framesStart;
        long total = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(SizesPerRead * 4);
        try
        {
            for (var done = 0; done < count;)
            {
                var n = Math.Min(SizesPerRead, count - done);
                var span = buffer.AsSpan(0, n * 4);
                file.ReadExactly(span);
                for (var i = 0; i < n; i++)
                {
                    var size = BinaryPrimitives.ReadUInt32LittleEndian(span[(i * 4)..]);
                    if (size == 0) return $"Frame {done + i} has a stored size of 0.";
                    // At most 2^31 sizes below 2^32 each: the total stays below 2^63.
                    total += size;
                    if (total > budget)
                        return $"The frames up to frame {done + i} total {total} bytes, more than the {budget} bytes after the table.";
                    sizes[done + i] = size;
                }
                done += n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var offsets = new long[count];
        var offset = framesStart;
        for (var i = 0; i < count; i++)
        {
            offsets[i] = offset;
            offset += sizes[i];
        }
        table = new ChunkedFileTable(chunkBytes, logicalBytes, chunkCount, framesStart, offsets, sizes);
        return null;
    }
}
