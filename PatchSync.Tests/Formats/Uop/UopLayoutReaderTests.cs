using System.Buffers.Binary;
using PatchSync.Common.Chunking;
using PatchSync.Formats.Uop;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Formats.Uop;

public sealed class UopLayoutReaderTests
{
    private const int Capacity = 2;

    /// <summary>5 entries in blocks of 2: three blocks, the last with one empty slot.</summary>
    private static byte[] Valid() => SyntheticUop.Build(SyntheticUop.RandomEntries(5, 300, seed: 7, headerLength: 4), Capacity);

    private static (bool Ok, UopLayout? Layout, string? Reason) Read(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        var ok = UopLayoutReader.TryRead(ms, out var layout, out var reason);
        return (ok, layout, reason);
    }

    private static long BlockOffset(byte[] file, int index)
    {
        var block = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(12));
        for (var i = 0; i < index; i++) block = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)block + 4));
        return block;
    }

    private static int Slot(byte[] file, int block, int slot) => (int)BlockOffset(file, block) + 12 + 34 * slot;

    [Fact]
    public void Reads_EntriesAcrossTwoBlocks()
    {
        var entries = SyntheticUop.RandomEntries(3, 500, seed: 1, headerLength: 8);
        var file = SyntheticUop.Build(entries, blockCapacity: 2);

        var (ok, layout, reason) = Read(file);

        Assert.True(ok, reason);
        Assert.Null(reason);
        Assert.Equal(file.Length, layout!.FileLength);
        Assert.Equal(2, layout.Blocks.Count);
        Assert.Equal(new UopBlock(SyntheticUop.FirstBlock, 2), layout.Blocks[0]);
        Assert.Equal(BlockOffset(file, 1), layout.Blocks[1].Offset);
        Assert.Equal(3, layout.Entries.Count);
        for (var i = 0; i < 3; i++)
        {
            var e = layout.Entries[i];
            Assert.Equal(entries[i].NameHash, e.NameHash);
            Assert.Equal(8, e.HeaderLength);
            Assert.Equal(500, e.CompressedSize);
            Assert.Equal(1000, e.DecompressedSize);
            Assert.Equal((short)1, e.Compression);
            Assert.Equal(entries[i].Stored, file.AsSpan((int)e.Offset + 8, 500).ToArray());
        }
    }

    [Fact]
    public void Skips_EmptySlots()
    {
        var file = Valid();
        // Slot 0 of block 1: a non-zero offset with an empty range (F17) is skipped too.
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 1, 0) + 8), 0);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 1, 0) + 12), 0);

        var (ok, layout, reason) = Read(file);

        Assert.True(ok, reason);
        Assert.Equal(3, layout!.Blocks.Count);
        Assert.Equal(Capacity, layout.Blocks[2].EntryCount);
        // 5 written entries: one zeroed above, plus the last block's empty slot was never an entry.
        Assert.Equal(4, layout.Entries.Count);
        Assert.All(layout.Entries, e => Assert.True(e.Offset != 0 && e.HeaderLength + e.CompressedSize > 0));
    }

    [Fact]
    public void Empty_NoBlocks_IsValid()
    {
        var (ok, layout, reason) = Read(SyntheticUop.Build([]));
        Assert.True(ok, reason);
        Assert.Empty(layout!.Blocks);
        Assert.Empty(layout.Entries);
    }

    public static TheoryData<string> HostileCases =>
    [
        // Ported from ContainerAssemblerHostileLayoutTests (the reader analogues).
        "entryCountHuge", "entryCountNegative", "blockOffsetMax", "blockOffsetNegative", "blockOffsetPastEof",
        "blockExtendsPastEof", "blockCountHuge",
        // Reader-specific.
        "chainCycle", "chainSelfLoop", "blockAtLengthMinus11", "entryCountAboveRemaining", "entryPastEof",
        "entryOffsetNegative", "headerLengthNegative", "compressedSizeNegative", "decompressedSizeNegative",
        "entryRangeOverflow", "blockOverlapsHeader", "blocksOverlap", "badMagic", "truncatedHeader", "truncatedTable",
        "overlappingSlotChain",
    ];

    [Theory]
    [MemberData(nameof(HostileCases))]
    public void Rejects(string kind)
    {
        var file = Valid();
        var b0 = (int)BlockOffset(file, 0);
        var b1 = (int)BlockOffset(file, 1);
        var b2 = (int)BlockOffset(file, 2);
        switch (kind)
        {
            case "entryCountHuge": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(b0), int.MaxValue); break;
            case "entryCountNegative": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(b0), -1); break;
            case "blockOffsetMax": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), long.MaxValue); break;
            case "blockOffsetNegative": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), -1); break;
            case "blockOffsetPastEof": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b0 + 4), file.Length + 1); break;
            case "blockExtendsPastEof":
                // The last block's table claims one more slot than the file holds after it.
                BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b1 + 4), file.Length - 12 - 33);
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(file.Length - 12 - 33), 1);
                break;
            case "blockCountHuge":
            {
                // A chain of ~3900 blocks stepping one byte at a time (more than fileLength / 12): the tables overlap.
                file = new byte[4096];
                "MYP\0"u8.CopyTo(file);
                BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), 100);
                for (var at = 100; at < 4000; at++) BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(at + 4), at + 1);
                break;
            }
            case "chainCycle": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b2 + 4), b1); break;
            case "chainSelfLoop": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b1 + 4), b1); break;
            case "blockAtLengthMinus11": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b2 + 4), file.Length - 11); break;
            case "entryCountAboveRemaining":
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(b2), (file.Length - b2 - 12) / 34 + 1);
                break;
            case "entryPastEof": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 2, 0) + 12), file.Length); break;
            case "entryOffsetNegative": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(Slot(file, 0, 1)), -5); break;
            case "headerLengthNegative": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 0, 1) + 8), -4); break;
            case "compressedSizeNegative": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 1, 1) + 12), -300); break;
            case "decompressedSizeNegative": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 1, 1) + 16), -1); break;
            case "entryRangeOverflow":
                BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(Slot(file, 0, 0)), long.MaxValue - 100);
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(Slot(file, 0, 0) + 8), int.MaxValue);
                break;
            case "blockOverlapsHeader": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), 10); break;
            case "blocksOverlap": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b1 + 4), b0 + 40); break;
            case "badMagic": file[0] = (byte)'X'; break;
            case "truncatedHeader": file = file[..27]; break;
            case "truncatedTable": file = file[..(b0 + 40)]; break;
            case "overlappingSlotChain": file = OverlappingSlotChain(); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }

        using var ms = new MemoryStream(file, writable: false);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ok = UopLayoutReader.TryRead(ms, out var layout, out var reason);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(ok);
        Assert.Null(layout);
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.True(allocated < 4 << 20, $"allocated {allocated} bytes before rejecting");
        AssertOpaque(file);
        PluginAllocation.GetChunksAllocationBounded(new UopFormat(), file);
    }

    /// <summary>
    /// ~100 KB with N = 2896 slots on a 34-byte grid: the first block at B holds N slots, and bytes 22..33 of slot k form
    /// a block header at B + 34(k + 1) with N - k - 1 slots and next B + 34(k + 2), so each block re-reads the tail of the
    /// previous one. Every slot is a valid 1-byte entry. Walking the whole chain would parse ~2^22 slots.
    /// </summary>
    private static byte[] OverlappingSlotChain()
    {
        const int n = 2896;
        const int b = SyntheticUop.FirstBlock;
        var data = b + 12 + 34 * n;
        var file = new byte[data + n];
        "MYP\0"u8.CopyTo(file);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), b);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(b), n);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(b + 4), b + 34);
        for (var k = 0; k < n; k++)
        {
            var slot = file.AsSpan(b + 12 + 34 * k, 34);
            BinaryPrimitives.WriteInt64LittleEndian(slot, data + k);
            BinaryPrimitives.WriteInt32LittleEndian(slot[12..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(slot[16..], 1);
            // Bytes 22..33: the block header at B + 34(k + 1); compression (bytes 32..33) is the top of `next`, so 0.
            BinaryPrimitives.WriteInt32LittleEndian(slot[22..], n - k - 1);
            BinaryPrimitives.WriteInt64LittleEndian(slot[26..], k == n - 1 ? 0 : b + 34 * (k + 2));
        }
        return file;
    }

    [Fact]
    public void OverlappingSlotChain_IsRejectedAfterTwoBlocks()
    {
        var file = OverlappingSlotChain();
        var (ok, _, reason) = Read(file);
        Assert.False(ok);
        Assert.Contains("overlap", reason);
    }

    [Fact]
    public void EmptyBlockChain_CountsTowardSlotCap()
    {
        // 100 non-overlapping zero-slot blocks: within the table budget, but each counts as one slot.
        var file = new byte[SyntheticUop.FirstBlock + 12 * 100];
        "MYP\0"u8.CopyTo(file);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), SyntheticUop.FirstBlock);
        for (var i = 0; i < 100; i++)
            BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(SyntheticUop.FirstBlock + 12 * i + 4),
                i == 99 ? 0 : SyntheticUop.FirstBlock + 12 * (i + 1));
        using var ms = new MemoryStream(file, writable: false);

        Assert.True(UopLayoutReader.TryRead(ms, 100, out var layout, out var reason), reason);
        Assert.Equal(100, layout!.Blocks.Count);
        Assert.False(UopLayoutReader.TryRead(ms, 99, out layout, out reason));
        Assert.Null(layout);
        Assert.Contains("99 entry slots", reason);
    }

    /// <summary>A file the reader rejects is cut exactly like a plain file (offset, length and hash).</summary>
    private static void AssertOpaque(byte[] file)
    {
        using var a = new MemoryStream(file, writable: false);
        using var b = new MemoryStream(file, writable: false);
        var plain = new FastCDCChunker().Chunk(a, ReleaseFixture.SmallChunks).ToList();
        var chunks = new UopFormat().GetChunks(b, ReleaseFixture.SmallChunks).ToList();
        Assert.Equal(plain.Count, chunks.Count);
        for (var i = 0; i < plain.Count; i++)
        {
            Assert.Equal(plain[i].Offset, chunks[i].Offset);
            Assert.Equal(plain[i].Length, chunks[i].Length);
            Assert.Equal(plain[i].Hash, chunks[i].Hash);
        }
    }

    [Fact]
    public void Fuzz_RandomTruncationAndBitFlips_NeverThrows()
    {
        var baseline = Valid();
        var plugin = new UopFormat();
        var options = ReleaseFixture.SmallChunks;
        var rng = new Random(12345);
        var rejected = 0;
        for (var i = 0; i < 1000; i++)
        {
            var file = (byte[])baseline.Clone();
            if (rng.Next(4) == 0) file = file[..rng.Next(file.Length)];
            var flips = rng.Next(1, 9);
            for (var f = 0; f < flips && file.Length > 0; f++)
            {
                // Mostly the header and tables (where flips matter), sometimes anywhere.
                var at = rng.Next(3) == 0 ? rng.Next(file.Length) : Structural(baseline, rng) % file.Length;
                file[at] ^= (byte)(1 << rng.Next(8));
            }

            var (ok, _, reason) = Read(file);
            if (!ok)
            {
                rejected++;
                Assert.False(string.IsNullOrEmpty(reason));
                AssertOpaque(file);
            }
            using var ms = new MemoryStream(file, writable: false);
            long end = 0;
            foreach (var c in plugin.GetChunks(ms, options))
            {
                Assert.Equal(end, c.Offset);
                end = c.End;
            }
            Assert.Equal(file.Length, end);
            PluginAllocation.GetChunksAllocationBounded(plugin, file, options);
        }
        Assert.True(rejected > 0, "the mutations never produced a rejected file");
    }

    /// <summary>A random byte position in the header or one of the block tables.</summary>
    private static int Structural(byte[] file, Random rng)
    {
        var pick = rng.Next(4);
        if (pick == 0) return rng.Next(SyntheticUop.HeaderSize);
        var block = (int)BlockOffset(file, pick - 1);
        return block + rng.Next(12 + 34 * Capacity);
    }
}
