using System.Security.Cryptography;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Formats;

public sealed class UnitTilerTests
{
    private static readonly ChunkingOptions Options = new() { MinSize = 256, AverageSize = 1024, MaxSize = 4096 };
    private static readonly FastCDCChunker Chunker = new();

    private static List<ChunkBoundary> Tile(byte[] data, IReadOnlyList<FormatUnit> units) =>
        UnitTiler.Tile(new MemoryStream(data, writable: false), units, Options, Chunker).ToList();

    /// <summary>FastCDC run on <paramref name="data"/>[start..start+length] alone, shifted to file offsets.</summary>
    private static List<ChunkBoundary> CdcAt(byte[] data, long start, long length) =>
        Chunker.Chunk(new MemoryStream(data, (int)start, (int)length, writable: false), Options)
            .Select(c => c with { Offset = c.Offset + start }).ToList();

    private static List<ChunkBoundary> Within(List<ChunkBoundary> chunks, long start, long end) =>
        chunks.Where(c => c.Offset >= start && c.End <= end).ToList();

    private static void AssertSameChunks(List<ChunkBoundary> expected, List<ChunkBoundary> actual)
    {
        Assert.Equal(expected.Select(c => (c.Offset, c.Length)), actual.Select(c => (c.Offset, c.Length)));
        Assert.Equal(expected.Select(c => Convert.ToHexString(c.Hash)), actual.Select(c => Convert.ToHexString(c.Hash)));
    }

    private static void AssertTiles(byte[] data, List<ChunkBoundary> chunks)
    {
        long expected = 0;
        foreach (var c in chunks)
        {
            Assert.Equal(expected, c.Offset);
            Assert.InRange(c.Length, 1, ReleaseValidator.MaxChunkSize);
            Assert.Equal(SHA256.HashData(data.AsSpan((int)c.Offset, c.Length)), c.Hash);
            expected = c.End;
        }
        Assert.Equal(data.Length, expected);
    }

    [Fact]
    public void Tile_CoversFileExactly_HashesCorrect()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var rng = new Random(seed);
            var units = new List<FormatUnit>();
            long pos = 0;
            var segments = rng.Next(0, 40);
            for (var s = 0; s < segments; s++)
            {
                if (rng.Next(3) == 0) pos += rng.Next(1, 3000); // gap
                var length = rng.Next(4) switch
                {
                    0 => rng.Next(1, Options.MinSize),
                    1 => rng.Next(Options.MinSize, Options.MaxSize + 1),
                    2 => rng.Next(Options.MaxSize + 1, 20_000),
                    _ => rng.Next(1, 200),
                };
                units.Add(new FormatUnit(pos, length, Splittable: rng.Next(2) == 0));
                pos += length;
            }
            if (rng.Next(2) == 0) pos += rng.Next(1, 3000); // trailing gap
            var data = TestTrees.Random((int)pos, 1000 + seed);

            var chunks = Tile(data, units);

            AssertTiles(data, chunks);
            var boundaries = chunks.Select(c => c.Offset).Append(data.Length).ToHashSet();
            foreach (var u in units.Where(u => u.Length >= Options.MinSize))
            {
                Assert.Contains(u.Offset, boundaries);
                Assert.Contains(u.Offset + u.Length, boundaries);
            }
        }
    }

    [Fact]
    public void Tile_GapsUseFastCdc()
    {
        var data = TestTrees.Random(5000 + 600 + 3000 + 700 + 2000, 1);
        var units = new[] { new FormatUnit(5000, 600, false), new FormatUnit(8600, 700, false) };

        var chunks = Tile(data, units);

        AssertTiles(data, chunks);
        AssertSameChunks(CdcAt(data, 0, 5000), Within(chunks, 0, 5000));
        AssertSameChunks(CdcAt(data, 5600, 3000), Within(chunks, 5600, 8600));
        AssertSameChunks(CdcAt(data, 9300, 2000), Within(chunks, 9300, data.Length));
        Assert.Single(Within(chunks, 5000, 5600));
        Assert.Single(Within(chunks, 8600, 9300));
    }

    [Fact]
    public void Tile_AtomicUnitAboveMaxSize_IsOneChunk()
    {
        var data = TestTrees.Random(100 + 30_000 + 100, 2);

        var chunks = Tile(data, [new FormatUnit(100, 30_000, Splittable: false)]);

        AssertTiles(data, chunks);
        var unit = Assert.Single(Within(chunks, 100, 30_100));
        Assert.Equal((100L, 30_000), (unit.Offset, unit.Length));
    }

    [Fact]
    public void Tile_SplittableUnitAboveMaxSize_IsCdcSplit()
    {
        var data = TestTrees.Random(100 + 30_000 + 100, 3);

        var chunks = Tile(data, [new FormatUnit(100, 30_000, Splittable: true)]);

        AssertTiles(data, chunks);
        var inside = Within(chunks, 100, 30_100);
        Assert.True(inside.Count > 1);
        AssertSameChunks(CdcAt(data, 100, 30_000), inside);
    }

    [Fact]
    public void Tile_SplittableUnitUpToMaxSize_IsAtomic()
    {
        // Splittable only matters above MaxSize: a unit of MaxSize or less is one chunk, and small ones are grouped
        // exactly like atomic ones.
        var data = TestTrees.Random(Options.MaxSize + 50 * 100, 4);
        var whole = Tile(data, [new FormatUnit(0, Options.MaxSize, Splittable: true)]);
        Assert.Equal((0L, Options.MaxSize), (whole[0].Offset, whole[0].Length));

        FormatUnit[] Small(bool splittable) => Enumerable.Range(0, 50)
            .Select(i => new FormatUnit(Options.MaxSize + i * 100L, 100, splittable)).ToArray();
        var asSplittable = Tile(data, Small(true));
        AssertSameChunks(Tile(data, Small(false)), asSplittable);
        Assert.True(Within(asSplittable, Options.MaxSize, data.Length).Count < 50);
    }

    [Fact]
    public void Tile_UnitAbove4MiB_IsCdcSplit_AllChunksWithinLimit()
    {
        const int big = ReleaseValidator.MaxChunkSize + 1000;
        var data = TestTrees.Random(big + ReleaseValidator.MaxChunkSize, 5);
        FormatUnit[] units =
        [
            new(0, big, Splittable: false),
            new(big, ReleaseValidator.MaxChunkSize, Splittable: false),
        ];

        var chunks = Tile(data, units);

        AssertTiles(data, chunks);
        var inside = Within(chunks, 0, big);
        Assert.All(inside, c => Assert.True(c.Length <= Options.MaxSize));
        AssertSameChunks(CdcAt(data, 0, big), inside);
        var exact = Assert.Single(Within(chunks, big, data.Length));
        Assert.Equal(ReleaseValidator.MaxChunkSize, exact.Length);
    }

    [Fact]
    public void Tile_SmallUnitsGrouped_InsertingOneUnitChangesAtMostTwoGroups()
    {
        var rng = new Random(6);
        var units = Enumerable.Range(0, 2000).Select(_ => TestTrees.Random(rng.Next(50, 201), rng.Next())).ToList();
        var inserted = units.Take(1000).Append(TestTrees.Random(120, 77)).Concat(units.Skip(1000)).ToList();

        static HashSet<string> Hashes(List<byte[]> payloads, out int chunkCount)
        {
            var data = payloads.SelectMany(p => p).ToArray();
            var layout = new List<FormatUnit>();
            long pos = 0;
            foreach (var p in payloads)
            {
                layout.Add(new FormatUnit(pos, p.Length, Splittable: false));
                pos += p.Length;
            }
            var chunks = Tile(data, layout);
            AssertTiles(data, chunks);
            chunkCount = chunks.Count;
            return chunks.Select(c => Convert.ToHexString(c.Hash)).ToHashSet();
        }

        var v1 = Hashes(units, out var v1Count);
        var v2 = Hashes(inserted, out _);

        Assert.True(v1Count < units.Count / 2, $"expected grouping, got {v1Count} chunks for {units.Count} units");
        Assert.InRange(v1.Except(v2).Count(), 0, 3);
        Assert.InRange(v2.Except(v1).Count(), 0, 4);
    }

    [Theory]
    [InlineData(new long[] { 0, 100, 50, 100 })]   // overlap
    [InlineData(new long[] { 500, 100, 0, 100 })]  // unsorted
    [InlineData(new long[] { 900, 101 })]          // past the end
    [InlineData(new long[] { 1001, 1 })]           // starts past the end
    [InlineData(new long[] { -1, 10 })]            // negative offset
    [InlineData(new long[] { 0, 0 })]              // empty
    [InlineData(new long[] { 10, -5 })]            // negative length
    [InlineData(new long[] { 1, long.MaxValue })]  // end overflows
    public void Tile_Rejects_OverlapUnsortedOutOfRange(long[] layout)
    {
        var units = Enumerable.Range(0, layout.Length / 2)
            .Select(i => new FormatUnit(layout[2 * i], layout[2 * i + 1], false)).ToArray();
        // Thrown by the call itself, before enumeration, so a plugin can catch it and fall back to Opaque.
        Assert.Throws<InvalidDataException>(() =>
            UnitTiler.Tile(new MemoryStream(new byte[1000]), units, Options, Chunker));
    }

    [Fact]
    public void Tile_ManyGapsAndSmallRuns_AllocationBounded_GapsEqualFastCdc()
    {
        // Runs of 1–3 small units separated by gaps of 1 byte up to well past MaxSize, with larger units mixed in.
        var rng = new Random(21);
        var units = new List<FormatUnit>();
        var gaps = new List<(long Start, long Length)>();
        long pos = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var gap = rng.Next(10) switch { 0 => rng.Next(257, 3 * 4096), 1 => 256, _ => rng.Next(1, 40) };
            gaps.Add((pos, gap));
            pos += gap;
            for (var k = rng.Next(1, 4); k > 0; k--)
            {
                var length = rng.Next(20) == 0 ? rng.Next(256, 3000) : rng.Next(1, 200);
                units.Add(new FormatUnit(pos, length, Splittable: rng.Next(2) == 0));
                pos += length;
            }
        }
        var data = TestTrees.Random((int)pos + 100, 22);
        gaps.Add((pos, 100));

        // Allocation of a full enumeration (chunks not kept), after a warm-up.
        foreach (var _ in UnitTiler.Tile(new MemoryStream(data, writable: false), units, Options, Chunker)) { }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = 0;
        foreach (var _ in UnitTiler.Tile(new MemoryStream(data, writable: false), units, Options, Chunker)) count++;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var limit = (4L << 20) + 2L * data.Length + 64L * count;
        TestContext.Current.TestOutputHelper?.WriteLine($"Tile: {allocated} bytes allocated for {data.Length} bytes, {count} chunks");
        Assert.True(allocated < limit, $"Tile allocated {allocated} bytes for {data.Length} bytes ({count} chunks; limit {limit})");

        var chunks = Tile(data, units);
        AssertTiles(data, chunks);
        Assert.Equal(count, chunks.Count);
        // Every gap is chunked exactly as FastCDC chunks it alone.
        foreach (var (start, length) in gaps)
            AssertSameChunks(CdcAt(data, start, length), Within(chunks, start, start + length));
    }

    private static UnitTiler.TilePlan Plan(byte[] data, IReadOnlyList<FormatUnit> units) =>
        UnitTiler.Plan(new MemoryStream(data, writable: false), units, Options, new byte[Options.MaxSize], stopAtCap: false);

    [Fact]
    public void Tile_TooManyShortPieces_EqualsOpaque()
    {
        // 1-byte units with 1-byte gaps: 19,999 counted short gaps against a cap of 4 × (40,000 / 256) + 1.
        var data = TestTrees.Random(40_000, 30);
        var units = Enumerable.Range(0, 20_000).Select(i => new FormatUnit(2L * i, 1, false)).ToList();
        var plan = Plan(data, units);
        Assert.True(plan.Fragmented);
        Assert.Equal(4 * (40_000 / 256) + 1, plan.Cap);

        var chunks = Tile(data, units);

        AssertSameChunks(UnitTiler.Opaque(new MemoryStream(data), Options, Chunker).ToList(), chunks);
        Assert.True(chunks.Count <= data.Length / Options.MinSize + 1);
    }

    [Fact]
    public void Plan_ShortPiecesAtCap_NotFragmented_AboveCap_Fragmented()
    {
        // n small units, each after a 1-byte gap (the first gap is not counted): n - 1 short pieces. Single-unit runs
        // end at a gap, so their groups are not counted. The cap is 4 × (length / 256) + 1.
        static (byte[] Data, List<FormatUnit> Units) Layout(int n, int unit) =>
            (TestTrees.Random((unit + 1) * n, unit),
             Enumerable.Range(0, n).Select(i => new FormatUnit((unit + 1L) * i + 1, unit, false)).ToList());

        // 64 bytes per piece: length 128,000, cap 2001, 1999 short pieces.
        var (data, units) = Layout(2000, 63);
        var plan = Plan(data, units);
        Assert.Equal(1999, plan.ShortPieces);
        Assert.Equal(2001, plan.Cap);
        Assert.False(plan.Fragmented);

        // 63 bytes per piece: length 126,000, cap 1969, 1999 short pieces.
        var (dense, denseUnits) = Layout(2000, 62);
        var densePlan = Plan(dense, denseUnits);
        Assert.Equal(1969, densePlan.Cap);
        Assert.True(densePlan.Fragmented);
        AssertSameChunks(UnitTiler.Opaque(new MemoryStream(dense), Options, Chunker).ToList(), Tile(dense, denseUnits));
    }

    [Fact]
    public void Plan_AdjacentTinyUnits_AndHeaderGap_NotFragmented()
    {
        // tileart-like: a 100-byte header, then 5,000 adjacent 40-byte units, then a 10-byte tail.
        var data = TestTrees.Random(100 + 5000 * 40 + 10, 33);
        var units = Enumerable.Range(0, 5000).Select(i => new FormatUnit(100 + 40L * i, 40, false)).ToList();

        var plan = Plan(data, units);
        var chunks = Tile(data, units);

        Assert.False(plan.Fragmented);
        Assert.InRange(plan.ShortPieces, 0, plan.Cap);
        AssertTiles(data, chunks);
        // Grouped by units, not opaque: a chunk starts at the first unit.
        Assert.Contains(chunks, c => c.Offset == 100);
        Assert.Equal(plan.Groups.Count + chunks.Count(c => c.Offset < 100 || c.Offset >= 100 + 5000 * 40), chunks.Count);
    }

    [Fact]
    public void Opaque_EqualsDefaultChunker()
    {
        var data = TestTrees.Random(50_000, 8);
        var expected = Chunker.Chunk(new MemoryStream(data), Options).ToList();

        AssertSameChunks(expected, UnitTiler.Opaque(new MemoryStream(data), Options, Chunker).ToList());
        AssertSameChunks(expected, Tile(data, []));
    }

    [Theory]
    [InlineData("count past EOF")]
    [InlineData("unit past EOF")]
    [InlineData("no magic")]
    [InlineData("truncated")]
    public void TestUnitsFormat_UnparseableFile_EqualsDefaultChunker(string corruption)
    {
        var data = TestUnitsFormat.Create([TestTrees.Random(3000, 9), TestTrees.Random(5000, 10)]);
        switch (corruption)
        {
            case "count past EOF": data[4] = 0xFF; data[5] = 0xFF; data[6] = 0xFF; data[7] = 0x7F; break;
            case "unit past EOF": data[14] = 0x01; break; // second unit's length + 64 KiB
            case "no magic": data[0] = (byte)'X'; break;
            case "truncated": data = data[..6]; break;
        }
        var expected = Chunker.Chunk(new MemoryStream(data), Options).ToList();

        var actual = new TestUnitsFormat().GetChunks(new MemoryStream(data), Options).ToList();

        AssertSameChunks(expected, actual);
    }
}
