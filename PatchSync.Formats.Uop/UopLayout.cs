using System.Buffers;
using System.Buffers.Binary;

namespace PatchSync.Formats.Uop;

/// <summary>The parsed structure of a UOP (MYP) container: its block tables and non-empty entries.</summary>
/// <param name="FileLength">Length of the container the layout was read from.</param>
/// <param name="Blocks">Block tables in chain order.</param>
/// <param name="Entries">Non-empty entries in table order (empty slots are skipped).</param>
internal sealed record UopLayout(long FileLength, IReadOnlyList<UopBlock> Blocks, IReadOnlyList<UopEntry> Entries);

/// <summary>A block table; it spans <c>[Offset, Offset + 12 + 34 × EntryCount)</c>.</summary>
internal readonly record struct UopBlock(long Offset, int EntryCount);

/// <summary>
/// A table entry. Its bytes in the file are <c>[Offset, Offset + HeaderLength + CompressedSize)</c>: a per-entry
/// header followed by the stored (possibly compressed) data. Entries are identified only by their name hash.
/// </summary>
internal readonly record struct UopEntry(
    long Offset, int HeaderLength, int CompressedSize, int DecompressedSize, ulong NameHash, short Compression);

/// <summary>
/// Reads a UOP container's header and block chain. Every value is untrusted: each is checked against the file length
/// and fixed caps before it is used to seek or allocate, arithmetic cannot overflow, and the block chain cannot loop.
/// </summary>
internal static class UopLayoutReader
{
    /// <summary>Size of the file header: magic, version, signature, first block, block capacity, file count.</summary>
    public const int HeaderSize = 28;

    /// <summary>Size of a block header: entry count, next block.</summary>
    public const int BlockHeaderSize = 12;

    /// <summary>Size of one table entry.</summary>
    public const int EntrySize = 34;

    /// <summary>Most entry slots across all blocks; a block with no slots counts as one.</summary>
    public const int MaxEntries = 1 << 22;

    private const uint Magic = 0x0050594D; // "MYP\0" little-endian
    private const int SlotsPerRead = 1024;

    /// <summary>
    /// Reads the layout of <paramref name="container"/> (readable and seekable; repositioned). Returns false with a
    /// reason for anything that is not a well-formed UOP file; never throws for data reasons.
    /// </summary>
    public static bool TryRead(Stream container, out UopLayout? layout, out string? reason) =>
        TryRead(container, MaxEntries, out layout, out reason);

    /// <summary><see cref="TryRead(Stream, out UopLayout?, out string?)"/> with a lower slot cap (tests).</summary>
    internal static bool TryRead(Stream container, int maxSlots, out UopLayout? layout, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(container);
        if (!container.CanRead || !container.CanSeek)
            throw new ArgumentException("The container stream must be readable and seekable.", nameof(container));
        layout = null;
        try
        {
            reason = Read(container, maxSlots, out layout);
        }
        catch (EndOfStreamException)
        {
            // The file shrank while being read.
            reason = "The file ended inside a table.";
        }
        if (reason is not null) layout = null;
        return reason is null;
    }

    private static string? Read(Stream container, int maxSlots, out UopLayout? layout)
    {
        layout = null;
        var length = container.Length;
        if (length < HeaderSize) return $"The file ({length} bytes) is shorter than the {HeaderSize}-byte header.";

        Span<byte> header = stackalloc byte[HeaderSize];
        container.Position = 0;
        container.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) return "The file does not start with MYP\\0.";
        var next = BinaryPrimitives.ReadInt64LittleEndian(header[12..]);

        // Block tables may not overlap the header or each other, so together they fit in the bytes after the header.
        // Checking the running total before a block's slots are read bounds the work and memory by the file length
        // even for a chain whose tables overlap (that is rejected in full after the walk).
        var tableBudget = length - HeaderSize;
        long tableBytes = 0;
        var blocks = new List<UopBlock>();
        var entries = new List<UopEntry>();
        var visited = new HashSet<long>();
        long totalSlots = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(SlotsPerRead * EntrySize);
        try
        {
            Span<byte> blockHeader = stackalloc byte[BlockHeaderSize];
            while (next != 0)
            {
                // Block header and table bounds, checked before any seek.
                if (next < HeaderSize)
                    return $"Block {blocks.Count} at offset {next} overlaps the file header.";
                if (next > length - BlockHeaderSize)
                    return $"Block {blocks.Count} at offset {next} lies past the end of the file ({length} bytes).";
                if (!visited.Add(next))
                    return $"The block chain loops back to offset {next}.";

                container.Position = next;
                container.ReadExactly(blockHeader);
                var count = BinaryPrimitives.ReadInt32LittleEndian(blockHeader);
                var following = BinaryPrimitives.ReadInt64LittleEndian(blockHeader[4..]);
                if (count < 0)
                    return $"Block {blocks.Count} at offset {next} has a negative entry count ({count}).";
                if (count > (length - next - BlockHeaderSize) / EntrySize)
                    return $"Block {blocks.Count} at offset {next} has {count} entries, more than the file holds.";
                // A block without slots still counts as one, so a chain of empty blocks is capped too.
                totalSlots += Math.Max(count, 1);
                if (totalSlots > maxSlots)
                    return $"The file has more than {maxSlots} entry slots.";
                tableBytes += BlockHeaderSize + (long)EntrySize * count;
                if (tableBytes > tableBudget)
                    return $"The block tables total {tableBytes} bytes, more than the file holds after its header; they overlap.";

                for (var done = 0; done < count;)
                {
                    var n = Math.Min(SlotsPerRead, count - done);
                    var slots = buffer.AsSpan(0, n * EntrySize);
                    container.ReadExactly(slots);
                    for (var i = 0; i < n; i++)
                    {
                        var error = ReadEntry(slots.Slice(i * EntrySize, EntrySize), length, entries);
                        if (error is not null) return $"Block {blocks.Count}, entry {done + i}: {error}";
                    }
                    done += n;
                }
                blocks.Add(new UopBlock(next, count));
                next = following;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // Block tables must not overlap each other (each lies after the header, checked above).
        var sorted = blocks.OrderBy(b => b.Offset).ToList();
        for (var i = 1; i < sorted.Count; i++)
            if (sorted[i].Offset < End(sorted[i - 1]))
                return $"The block tables at offsets {sorted[i - 1].Offset} and {sorted[i].Offset} overlap.";

        layout = new UopLayout(length, blocks, entries);
        return null;
    }

    /// <summary>The end of a block's table (header and slots).</summary>
    internal static long End(UopBlock block) => block.Offset + BlockHeaderSize + (long)EntrySize * block.EntryCount;

    private static string? ReadEntry(ReadOnlySpan<byte> slot, long length, List<UopEntry> entries)
    {
        var offset = BinaryPrimitives.ReadInt64LittleEndian(slot);
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(slot[8..]);
        var compressedSize = BinaryPrimitives.ReadInt32LittleEndian(slot[12..]);
        var decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(slot[16..]);
        var nameHash = BinaryPrimitives.ReadUInt64LittleEndian(slot[20..]);
        var compression = BinaryPrimitives.ReadInt16LittleEndian(slot[32..]);

        // An unused slot.
        if (offset == 0) return null;
        if (offset < 0 || offset > length) return $"offset {offset} is outside the file ({length} bytes).";
        if (headerLength < 0 || compressedSize < 0 || decompressedSize < 0)
            return $"negative size (header {headerLength}, compressed {compressedSize}, decompressed {decompressedSize}).";
        // Both sizes are below 2^31, so the sum cannot overflow; offset <= length keeps the subtraction in range.
        var extent = (long)headerLength + compressedSize;
        if (extent > length - offset) return $"its bytes ({offset}+{extent}) end past the file ({length} bytes).";
        // An empty range holds no bytes, so it is no unit (F17).
        if (extent == 0) return null;
        entries.Add(new UopEntry(offset, headerLength, compressedSize, decompressedSize, nameHash, compression));
        return null;
    }
}
