using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Formats.Uop;

public sealed class UopFormatTests
{
    private static readonly ChunkingOptions Small = ReleaseFixture.SmallChunks;
    private readonly UopFormat _plugin = new();

    private List<ChunkBoundary> Chunks(byte[] file, ChunkingOptions? options = null)
    {
        using var ms = new MemoryStream(file, writable: false);
        return _plugin.GetChunks(ms, options ?? Small).ToList();
    }

    private static List<ChunkBoundary> Plain(byte[] file, ChunkingOptions? options = null)
    {
        using var ms = new MemoryStream(file, writable: false);
        return new FastCDCChunker().Chunk(ms, options ?? Small).ToList();
    }

    private static void AssertTiles(byte[] file, List<ChunkBoundary> chunks)
    {
        long end = 0;
        foreach (var c in chunks)
        {
            Assert.Equal(end, c.Offset);
            Assert.InRange(c.Length, 1, 4 << 20);
            Assert.Equal(SHA256.HashData(file.AsSpan((int)c.Offset, c.Length)), c.Hash);
            end = c.End;
        }
        Assert.Equal(file.Length, end);
    }

    private static void AssertEqualChunks(List<ChunkBoundary> expected, List<ChunkBoundary> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Offset, actual[i].Offset);
            Assert.Equal(expected[i].Length, actual[i].Length);
            Assert.Equal(expected[i].Hash, actual[i].Hash);
        }
    }

    private static long FirstBlock(byte[] file) => BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(12));

    [Fact]
    public void Detect_UopExtensionAndMagic()
    {
        var head = SyntheticUop.Build(SyntheticUop.RandomEntries(1, 10, 1))[..64];
        Assert.Equal("uop-v1", _plugin.FormatId);
        Assert.Equal(UopFormat.Id, _plugin.FormatId);
        Assert.True(_plugin.Detect("gumpartLegacyMUL.uop", head));
        Assert.True(_plugin.Detect("Data/MAP0LEGACYMUL.UOP", head));
        Assert.False(_plugin.Detect("gumpartLegacyMUL.mul", head));
        Assert.False(_plugin.Detect("x.uop", "MYP"u8));
        Assert.False(_plugin.Detect("x.uop", "MYQ\0"u8));
    }

    [Fact]
    public void Units_AreEntryData_HeadersAndTablesAreGaps()
    {
        var entries = SyntheticUop.RandomEntries(6, 600, seed: 3, headerLength: 12);
        var file = SyntheticUop.Build(entries, blockCapacity: 4);

        var chunks = Chunks(file);

        AssertTiles(file, chunks);
        for (var i = 0; i < entries.Count; i++)
        {
            var unit = SyntheticUop.DataBytes(file, i, blockCapacity: 4);
            Assert.Equal(600, unit.Length);
            // Each 600-byte data unit (MinSize 256 <= length <= MaxSize 1024) is exactly one chunk.
            Assert.Single(chunks, c => c.Hash.AsSpan().SequenceEqual(SHA256.HashData(unit)));
        }
        // The header, padding, first table and first entry header are one gap, ending at the first data unit.
        var firstData = FirstBlock(file) + 12 + 34 * 4 + 12;
        Assert.Contains(chunks, c => c.End == firstData);
        Assert.Contains(chunks, c => c.Offset == firstData && c.Length == 600);
        // The second entry header is a 12-byte chunk between two data units.
        Assert.Contains(chunks, c => c.Offset == firstData + 600 && c.Length == 12);
    }

    [Fact]
    public void HeaderOnlyChange_ReusesEveryDataUnit()
    {
        // A repack rewrites every per-entry header (a timestamp) and leaves the stored data byte-identical.
        var entries = SyntheticUop.RandomEntries(40, 200, seed: 5, headerLength: 12);
        var v1 = SyntheticUop.Build(entries, seed: 1);
        var v2 = SyntheticUop.Build(entries, seed: 2);
        Assert.Equal(v1.Length, v2.Length);

        static long NewBytes(List<ChunkBoundary> before, List<ChunkBoundary> after)
        {
            var known = before.Select(c => Convert.ToHexString(c.Hash)).ToHashSet();
            return after.Where(c => !known.Contains(Convert.ToHexString(c.Hash))).Sum(c => (long)c.Length);
        }

        var before = Chunks(v1);
        var after = Chunks(v2);
        var plugin = NewBytes(before, after);
        var plain = NewBytes(Plain(v1), Plain(v2));

        for (var i = 0; i < entries.Count; i++)
        {
            var data = SHA256.HashData(SyntheticUop.DataBytes(v2, i));
            Assert.Contains(before, c => c.Hash.AsSpan().SequenceEqual(data));
            Assert.Contains(after, c => c.Hash.AsSpan().SequenceEqual(data));
        }
        // New bytes: 39 headers between data units, plus the chunks of the leading gap that hold header 0.
        Assert.InRange(plugin, 40 * 12, 39 * 12 + 2 * Small.MaxSize);
        Assert.True(plugin < plain / 4, $"plugin {plugin} vs plain {plain}");
    }

    [Fact]
    public void LargeEntries_AreCdcSplit_CompressedOrNot()
    {
        var big = TestTrees.Random(20_000, 5);
        var compressed = TestTrees.Random(20_000, 6);
        var file = SyntheticUop.Build(
        [
            new SyntheticUopEntry(1, big, Compression: 0),
            new SyntheticUopEntry(2, compressed, Compression: 1),
        ]);
        var bigOffset = FirstBlock(file) + 12 + 34 * 100;
        var largeOptions = new ChunkingOptions { MinSize = 256, AverageSize = 512, MaxSize = 4096 };

        var chunks = Chunks(file, largeOptions);

        AssertTiles(file, chunks);
        foreach (var (start, length) in new[] { (bigOffset, big.Length), (bigOffset + big.Length, compressed.Length) })
        {
            var inside = chunks.Where(c => c.Offset >= start && c.End <= start + length).ToList();
            Assert.True(inside.Count > 1, $"the entry at {start} is split");
            Assert.Equal(length, inside.Sum(c => (long)c.Length));
        }
    }

    [Fact]
    public void TinyEntries_Grouped()
    {
        // tileart-like: 5000 small uncompressed entries.
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(5000, 40, seed: 11, compression: 0));

        var chunks = Chunks(file);

        AssertTiles(file, chunks);
        Assert.True(chunks.Count <= file.Length / Small.MinSize * 2, $"{chunks.Count} chunks for {file.Length} bytes");
        Assert.True(chunks.Count < 5000 / 4, $"{chunks.Count} chunks: small entries are not grouped");
    }

    [Fact]
    public void DenseHeaders_AreUnitsGroupedWithData()
    {
        // More than two headers per MinSize bytes: headers join the small-unit groups instead of each being a gap.
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(5000, 40, seed: 12, headerLength: 12));
        Assert.True(UopLayoutReader.TryRead(new MemoryStream(file, writable: false), out var layout, out _));

        var units = UopFormat.Units(layout!, Small)!;
        var chunks = Chunks(file);

        Assert.Equal(10_000, units.Count);
        AssertTiles(file, chunks);
        Assert.True(chunks.Count < 5000 / 4, $"{chunks.Count} chunks: headers and small entries are not grouped");
    }

    [Fact]
    public void DuplicateIdenticalEntryRanges_CountOnce()
    {
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(3, 600, seed: 4));
        // Slot 2 duplicates slot 1's range (a shared entry).
        var table = (int)FirstBlock(file) + 12;
        file.AsSpan(table + 34, 34).CopyTo(file.AsSpan(table + 68));

        var chunks = Chunks(file);

        AssertTiles(file, chunks);
        Assert.Single(chunks, c => c.Hash.AsSpan().SequenceEqual(SHA256.HashData(SyntheticUop.DataBytes(file, 1))));
    }

    public static TheoryData<string> CorruptCases =>
        ["truncated", "badTable", "unitOverlapsUnit", "unitOverlapsHeader", "unitOverlapsTable", "notUop"];

    [Theory]
    [MemberData(nameof(CorruptCases))]
    public void Corrupt_IsOpaque_EqualsDefaultChunker(string kind)
    {
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(8, 700, seed: 9), blockCapacity: 4);
        var table = (int)FirstBlock(file) + 12;
        switch (kind)
        {
            case "truncated": file = file[..(file.Length - 100)]; break;
            case "badTable": BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(table - 12), -1); break;
            case "unitOverlapsUnit":
                // Entry 1 grows into entry 2.
                BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(table + 34 + 12), 800);
                break;
            case "unitOverlapsHeader": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(table), 20); break;
            case "unitOverlapsTable": BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(table), table + 10); break;
            case "notUop": file[0] = 0; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }

        AssertEqualChunks(Plain(file), Chunks(file));
    }

    [Fact]
    public void Valid_DiffersFromDefaultChunker()
    {
        // Guards the opaque test: a valid file is not cut like a plain one.
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(8, 700, seed: 9), blockCapacity: 4);
        Assert.NotEqual(Plain(file).Select(c => c.Offset), Chunks(file).Select(c => c.Offset));
    }

    [Fact]
    public void PublicSurface_HasNoStringEntryIdentifiers()
    {
        // Public fields and properties (record members included) of public types; method parameters are out of scope.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var assembly = typeof(UopFormat).Assembly;
        var offenders = new List<string>();
        foreach (var type in assembly.GetExportedTypes())
        {
            foreach (var p in type.GetProperties(flags))
                if (ContainsString(p.PropertyType) && p.Name != "FormatId")
                    offenders.Add($"{type.Name}.{p.Name}");
            foreach (var f in type.GetFields(flags))
                if (ContainsString(f.FieldType) && f.Name != "Id")
                    offenders.Add($"{type.Name}.{f.Name}");
        }
        Assert.Empty(offenders);
        Assert.Contains(typeof(UopFormat), assembly.GetExportedTypes());
        Assert.True(typeof(IFormatPlugin).IsAssignableFrom(typeof(UopFormat)));
    }

    private static bool ContainsString(Type type) =>
        type == typeof(string) || (type.IsGenericType && type.GetGenericArguments().Any(ContainsString))
        || (type.IsArray && ContainsString(type.GetElementType()!));
}
