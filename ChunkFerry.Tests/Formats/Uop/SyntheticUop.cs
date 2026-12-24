using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ChunkFerry.Tests.Formats.Uop;

/// <param name="NameHash">The entry's name hash (table field).</param>
/// <param name="Stored">The entry's stored bytes (compressed or not; the generator does not compress).</param>
/// <param name="Compression">The table's compression flag (0 = none).</param>
/// <param name="HeaderLength">Length of the per-entry header written before <paramref name="Stored"/> (seeded filler).</param>
public sealed record SyntheticUopEntry(ulong NameHash, byte[] Stored, short Compression, int HeaderLength = 0);

/// <summary>
/// Builds vanilla-UO-like <c>.uop</c> (MYP) files: a 28-byte header, zero padding to 0x200, then per block a table of
/// <c>blockCapacity</c> 34-byte slots (unused slots zeroed, so empty) followed by that block's entry data.
/// </summary>
public static class SyntheticUop
{
    public const int HeaderSize = 28;
    public const int SlotSize = 34;
    public const int FirstBlock = 0x200;

    public static byte[] Build(IReadOnlyList<SyntheticUopEntry> entries, int blockCapacity = 100, int seed = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(blockCapacity, 1);
        var rng = new Random(seed);
        using var ms = new MemoryStream();
        var header = new byte[HeaderSize];
        "MYP\0"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 5);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0xFD23EC43);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(12), entries.Count == 0 ? 0 : FirstBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)blockCapacity);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), entries.Count);
        ms.Write(header);
        ms.Write(new byte[FirstBlock - HeaderSize]);

        for (var first = 0; first < entries.Count; first += blockCapacity)
        {
            var count = Math.Min(blockCapacity, entries.Count - first);
            var blockStart = ms.Position;
            var table = new byte[12 + SlotSize * blockCapacity];
            BinaryPrimitives.WriteInt32LittleEndian(table, blockCapacity);
            ms.Write(table);
            for (var k = 0; k < count; k++)
            {
                var e = entries[first + k];
                var entryHeader = new byte[e.HeaderLength];
                rng.NextBytes(entryHeader);
                var slot = table.AsSpan(12 + SlotSize * k, SlotSize);
                BinaryPrimitives.WriteInt64LittleEndian(slot, ms.Position);
                BinaryPrimitives.WriteInt32LittleEndian(slot[8..], e.HeaderLength);
                BinaryPrimitives.WriteInt32LittleEndian(slot[12..], e.Stored.Length);
                BinaryPrimitives.WriteInt32LittleEndian(slot[16..], e.Compression == 0 ? e.Stored.Length : e.Stored.Length * 2);
                BinaryPrimitives.WriteUInt64LittleEndian(slot[20..], e.NameHash);
                BinaryPrimitives.WriteUInt32LittleEndian(slot[28..], BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(e.Stored)));
                BinaryPrimitives.WriteInt16LittleEndian(slot[32..], e.Compression);
                ms.Write(entryHeader);
                ms.Write(e.Stored);
            }
            var next = first + blockCapacity < entries.Count ? ms.Position : 0;
            BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(4), next);
            var end = ms.Position;
            ms.Position = blockStart;
            ms.Write(table);
            ms.Position = end;
        }
        return ms.ToArray();
    }

    /// <summary>The entry's stored bytes (its unit, without the per-entry header) as <see cref="Build"/> laid them out.</summary>
    public static byte[] DataBytes(byte[] file, int index, int blockCapacity = 100)
    {
        var block = (long)FirstBlock;
        for (var b = 0; b < index / blockCapacity; b++)
            block = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)block + 4));
        var slot = file.AsSpan((int)block + 12 + SlotSize * (index % blockCapacity), SlotSize);
        var offset = (int)BinaryPrimitives.ReadInt64LittleEndian(slot);
        var header = BinaryPrimitives.ReadInt32LittleEndian(slot[8..]);
        return file.AsSpan(offset + header, BinaryPrimitives.ReadInt32LittleEndian(slot[12..])).ToArray();
    }

    /// <summary><paramref name="count"/> random entries of <paramref name="length"/> bytes with seeded contents.</summary>
    public static List<SyntheticUopEntry> RandomEntries(int count, int length, int seed, short compression = 1, int headerLength = 0)
    {
        var rng = new Random(seed);
        var list = new List<SyntheticUopEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var stored = new byte[length];
            rng.NextBytes(stored);
            list.Add(new SyntheticUopEntry((ulong)rng.NextInt64(), stored, compression, headerLength));
        }
        return list;
    }
}
