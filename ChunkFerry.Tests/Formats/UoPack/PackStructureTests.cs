using System.Buffers.Binary;
using System.Text;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Formats.UoPack;

public sealed class PackStructureTests
{
    private const long RejectAllocationLimit = 4 << 20;

    [Fact]
    public void Header_ReadsDocumentedFields()
    {
        var bytes = new byte[20];
        "PPAK"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), 0x0102030405060708);

        Assert.True(PackFileHeader.TryRead(bytes, out var header));
        Assert.Equal(new PackFileHeader(PackMagic.PPAK, 1, 3, 0x0102030405060708), header);
        Assert.Equal(16, PackFileHeader.Size);
        Assert.False(PackFileHeader.TryRead(bytes.AsSpan(0, 15), out _));
    }

    [Fact]
    public void Magics_AreTheirAsciiTags_KnownAndRecordStoreSets()
    {
        string[] stores = ["GUMP", "FNTA", "FNTU", "CLIL", "SNDS", "MUSC", "MMAP", "SKLS", "STRD"];
        foreach (var field in typeof(PackMagic).GetFields().Where(f => f.IsLiteral))
        {
            var value = (uint)field.GetRawConstantValue()!;
            Assert.Equal(BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(field.Name)), value);
            Assert.True(PackMagic.IsKnown(value), field.Name);
            Assert.Equal(stores.Contains(field.Name), PackMagic.IsRecordStore(value));
        }
        Assert.Equal(27, typeof(PackMagic).GetFields().Count(f => f.IsLiteral));
        // Magics outside the format are not known.
        foreach (var retired in new[] { "HUES", "TLTD", "TLDX" })
            Assert.False(PackMagic.IsKnown(BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(retired))), retired);
        Assert.False(PackMagic.IsKnown(0));
    }

    [Fact]
    public void Kind3_TableRoundTrip()
    {
        var logical = SyntheticPack.Compressible(new Random(1), 200 * 1024);
        var file = SyntheticPack.Kind3(PackMagic.PPAK, logical, 64 * 1024);

        Assert.True(ChunkedFileTable.TryRead(new MemoryStream(file), out var table, out var reason), reason);
        Assert.Equal(64u * 1024, table!.ChunkBytes);
        Assert.Equal((ulong)logical.Length, table.LogicalBytes);
        Assert.Equal(4u, table.ChunkCount);
        Assert.Equal(32 + 4 * 4, table.FramesStart);
        var offset = table.FramesStart;
        for (var i = 0; i < 4; i++)
        {
            var expected = SyntheticPack.Zstd(logical.AsSpan(i * 65536, Math.Min(65536, logical.Length - i * 65536)), 3);
            Assert.Equal(offset, table.FrameOffsets[i]);
            Assert.Equal((uint)expected.Length, table.FrameSizes[i]);
            Assert.Equal(expected, file.AsSpan((int)offset, expected.Length).ToArray());
            offset += expected.Length;
        }
        Assert.Equal(file.Length, offset);

        // Trailing bytes after the last frame are tolerated (the plugin chunks them as a gap).
        Assert.True(ChunkedFileTable.TryRead(new MemoryStream([.. file, 1, 2, 3]), out var trailing, out _));
        Assert.Equal(table.FrameOffsets, trailing!.FrameOffsets);

        // An empty payload has no frames.
        Assert.True(ChunkedFileTable.TryRead(new MemoryStream(SyntheticPack.Kind3(PackMagic.PPAK, [], 1024)), out var empty, out _));
        Assert.Equal(0u, empty!.ChunkCount);
    }

    [Fact]
    public void RecordStore_TableRoundTrip()
    {
        var rng = new Random(2);
        SyntheticRecord[] records =
        [
            new(SyntheticPack.RandomBytes(rng, 300), 0),
            new(SyntheticPack.Compressible(rng, 5000), 2),
            new([], 0, AliasOf: 0),
            new([], 0),
            new(SyntheticPack.Compressible(rng, 70), 2),
        ];
        var file = SyntheticPack.RecordStore(PackMagic.GUMP, records, slotCount: 7);

        Assert.True(RecordStoreTable.TryRead(new MemoryStream(file), out var table, out var reason), reason);
        Assert.Equal(7u, table!.SlotCount);
        Assert.Equal(4u, table.RecordCount);
        Assert.Equal(32 + 8 * 7 + 24 * 4, table.PayloadStart);
        var expected = new[] { records[0], records[1], records[3], records[4] };
        var offset = (ulong)table.PayloadStart;
        for (var i = 0; i < expected.Length; i++)
        {
            var stored = SyntheticPack.Stored(expected[i]);
            Assert.Equal(new StoreRecord(offset, (uint)stored.Length, (uint)expected[i].Raw.Length, expected[i].Codec), table.Records[i]);
            Assert.Equal(stored, file.AsSpan((int)offset, stored.Length).ToArray());
            offset += (ulong)stored.Length;
        }
        Assert.Equal((ulong)file.Length, offset);
    }

    public static TheoryData<string> Kind3RejectCases =>
        ["shortFile", "chunkBytes0", "chunkBytesAbove2^30", "logicalBytes2^31", "chunkCountNotCeil", "chunkCountHuge",
         "tablePastEof", "frameSize0", "sizesPastEof", "lastSizePastEofByOne"];

    [Theory]
    [MemberData(nameof(Kind3RejectCases))]
    public void Kind3_Rejects(string kind)
    {
        var file = SyntheticPack.Kind3(PackMagic.PPAK, SyntheticPack.Compressible(new Random(3), 20_000), 4096);
        var fields = file.AsSpan(16);
        switch (kind)
        {
            case "shortFile": file = file[..31]; break;
            case "chunkBytes0": BinaryPrimitives.WriteUInt32LittleEndian(fields, 0); break;
            case "chunkBytesAbove2^30":
                BinaryPrimitives.WriteUInt32LittleEndian(fields, (1u << 30) + 1);
                BinaryPrimitives.WriteUInt32LittleEndian(fields[12..], 1);
                break;
            case "logicalBytes2^31":
                BinaryPrimitives.WriteUInt64LittleEndian(fields[4..], 1ul << 31);
                BinaryPrimitives.WriteUInt32LittleEndian(fields[12..], (uint)((1ul << 31) / 4096));
                break;
            case "chunkCountNotCeil": BinaryPrimitives.WriteUInt32LittleEndian(fields[12..], 4); break;
            case "chunkCountHuge":
                // A consistent table of 2^31 - 1 one-byte chunks in a small file.
                BinaryPrimitives.WriteUInt32LittleEndian(fields, 1);
                BinaryPrimitives.WriteUInt64LittleEndian(fields[4..], (1ul << 31) - 1);
                BinaryPrimitives.WriteUInt32LittleEndian(fields[12..], (1u << 31) - 1);
                break;
            case "tablePastEof": file = file[..(32 + 4 * 3)]; break;
            case "frameSize0": BinaryPrimitives.WriteUInt32LittleEndian(fields[(16 + 4 * 2)..], 0); break;
            case "sizesPastEof": BinaryPrimitives.WriteUInt32LittleEndian(fields[16..], uint.MaxValue); break;
            case "lastSizePastEofByOne":
            {
                var last = fields[(16 + 4 * 4)..];
                BinaryPrimitives.WriteUInt32LittleEndian(last, BinaryPrimitives.ReadUInt32LittleEndian(last) + 1);
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }

        using var ms = new MemoryStream(file, writable: false);
        ChunkedFileTable.TryRead(ms, out _, out _); // warm-up
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ok = ChunkedFileTable.TryRead(ms, out var table, out var reason);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(ok);
        Assert.Null(table);
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.True(allocated < RejectAllocationLimit, $"{allocated} bytes allocated");
        Assert.Equal(UoPackLayoutKind.Opaque, UoPackFormat.Analyze(ms).Kind);
        UoPackAssert.EqualsPlain(file);
        PluginAllocation.GetChunksAllocationBounded(new UoPackFormat(), file);
    }

    public static TheoryData<string> StoreRejectCases =>
        ["shortFile", "slotCount2^24+1", "recordCountAboveSlotCount", "slotTablePastEof", "recordTablePastEof",
         "offsetBeforePayloadStart", "offsetPastEof", "storedBytesPastEof", "codec0StoredNotRaw", "codec3"];

    [Theory]
    [MemberData(nameof(StoreRejectCases))]
    public void Store_Rejects(string kind)
    {
        var rng = new Random(4);
        var file = SyntheticPack.RecordStore(PackMagic.GUMP,
            [new(SyntheticPack.RandomBytes(rng, 500), 0), new(SyntheticPack.Compressible(rng, 3000), 2)], slotCount: 3);
        const int records = 32 + 8 * 3;
        switch (kind)
        {
            case "shortFile": file = file[..31]; break;
            case "slotCount2^24+1": BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), (1u << 24) + 1); break;
            case "recordCountAboveSlotCount": BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(20), 4); break;
            case "slotTablePastEof": file = file[..(32 + 8 * 2)]; break;
            case "recordTablePastEof": file = file[..(records + 24 + 10)]; break;
            case "offsetBeforePayloadStart": BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(records), records + 47); break;
            case "offsetPastEof": BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(records + 24), (ulong)file.Length + 1); break;
            case "storedBytesPastEof":
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(records + 24 + 8), uint.MaxValue);
                break;
            case "codec0StoredNotRaw": BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(records + 12), 499); break;
            case "codec3": BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(records + 24 + 16), 3); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }

        using var ms = new MemoryStream(file, writable: false);
        RecordStoreTable.TryRead(ms, out _, out _); // warm-up
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ok = RecordStoreTable.TryRead(ms, out var table, out var reason);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(ok);
        Assert.Null(table);
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.True(allocated < RejectAllocationLimit, $"{allocated} bytes allocated");
        Assert.Equal(UoPackLayoutKind.Opaque, UoPackFormat.Analyze(ms).Kind);
        UoPackAssert.EqualsPlain(file);
        PluginAllocation.GetChunksAllocationBounded(new UoPackFormat(), file);
    }

    [Fact]
    public void Store_HugeSlotCount_RejectedWithoutAllocating()
    {
        var file = new byte[64];
        "GUMP"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), 1u << 24);
        using var ms = new MemoryStream(file, writable: false);
        RecordStoreTable.TryRead(ms, out _, out _); // warm-up
        UoPackFormat.Analyze(ms);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var ok = RecordStoreTable.TryRead(ms, out _, out var reason);
        var analysis = UoPackFormat.Analyze(ms);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(ok);
        Assert.Contains("past the file", reason);
        Assert.Equal(UoPackLayoutKind.Opaque, analysis.Kind);
        Assert.True(allocated < 64 * 1024, $"{allocated} bytes allocated");
    }
}

/// <summary>Shared assertions for the UoPack plugin tests.</summary>
internal static class UoPackAssert
{
    public static readonly ChunkingOptions Small = ReleaseFixture.SmallChunks;

    public static List<ChunkBoundary> Chunks(byte[] file, ChunkingOptions? options = null)
    {
        using var ms = new MemoryStream(file, writable: false);
        return new UoPackFormat().GetChunks(ms, options ?? Small).ToList();
    }

    public static List<ChunkBoundary> Plain(byte[] file, ChunkingOptions? options = null)
    {
        using var ms = new MemoryStream(file, writable: false);
        return new FastCDCChunker().Chunk(ms, options ?? Small).ToList();
    }

    /// <summary>The plugin's chunks equal the default chunker's: offset, length and hash.</summary>
    public static void EqualsPlain(byte[] file, ChunkingOptions? options = null)
    {
        var expected = Plain(file, options);
        var actual = Chunks(file, options);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Offset, actual[i].Offset);
            Assert.Equal(expected[i].Length, actual[i].Length);
            Assert.Equal(expected[i].Hash, actual[i].Hash);
        }
    }

    /// <summary>The chunks tile the file back to back, each 1 B–4 MiB, each hash the SHA-256 of its bytes.</summary>
    public static void Tiles(byte[] file, IReadOnlyList<ChunkBoundary> chunks)
    {
        long end = 0;
        foreach (var c in chunks)
        {
            Assert.Equal(end, c.Offset);
            Assert.InRange(c.Length, 1, 4 << 20);
            Assert.Equal(System.Security.Cryptography.SHA256.HashData(file.AsSpan((int)c.Offset, c.Length)), c.Hash);
            end = c.End;
        }
        Assert.Equal(file.Length, end);
    }
}
