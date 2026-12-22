using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using PatchSync.Common.Chunking;
using PatchSync.Formats.Uop;
using PatchSync.SDK.Formats;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Formats.Uop;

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
    public void Units_AreEntryRanges_TablesAreGaps()
    {
        var entries = SyntheticUop.RandomEntries(6, 600, seed: 3, headerLength: 12);
        var file = SyntheticUop.Build(entries, blockCapacity: 4);

        var chunks = Chunks(file);

        AssertTiles(file, chunks);
        for (var i = 0; i < entries.Count; i++)
        {
            var unit = SyntheticUop.UnitBytes(file, i, blockCapacity: 4);
            Assert.Equal(12 + 600, unit.Length);
            // Each 612-byte unit (MinSize 256 <= length <= MaxSize 1024) is exactly one chunk.
            Assert.Single(chunks, c => c.Hash.AsSpan().SequenceEqual(SHA256.HashData(unit)));
        }
        // The bytes before the first unit (header, padding, first table) are chunked as a gap, ending at the unit.
        var firstUnitOffset = FirstBlock(file) + 12 + 34 * 4;
        Assert.Contains(chunks, c => c.End == firstUnitOffset);
        Assert.Contains(chunks, c => c.Offset == firstUnitOffset && c.Length == 612);
    }

    [Fact]
    public void UncompressedLargeEntry_IsCdcSplit()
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
        var inBig = chunks.Where(c => c.Offset >= bigOffset && c.End <= bigOffset + big.Length).ToList();
        Assert.True(inBig.Count > 1, "the uncompressed entry is split");
        Assert.Equal(big.Length, inBig.Sum(c => (long)c.Length));
        // The compressed entry (> MaxSize, not splittable) stays one chunk.
        Assert.Single(chunks, c => c.Offset == bigOffset + big.Length && c.Length == compressed.Length);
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
    public void DuplicateIdenticalEntryRanges_CountOnce()
    {
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(3, 600, seed: 4));
        // Slot 2 duplicates slot 1's range (a shared entry).
        var table = (int)FirstBlock(file) + 12;
        file.AsSpan(table + 34, 34).CopyTo(file.AsSpan(table + 68));

        var chunks = Chunks(file);

        AssertTiles(file, chunks);
        Assert.Single(chunks, c => c.Hash.AsSpan().SequenceEqual(SHA256.HashData(SyntheticUop.UnitBytes(file, 1))));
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
        // F18: public fields and properties (record members included) of public types; method parameters are out of scope.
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
