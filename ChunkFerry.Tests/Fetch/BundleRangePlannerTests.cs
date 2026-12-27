using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.Tests.Fetch;

public sealed class BundleRangePlannerTests
{
    private const int KiB = 1024;

    /// <summary>A release whose chunk table holds exactly <paramref name="chunks"/> (bundle, offset, compressedLength).</summary>
    private static LoadedRelease Release(params (int Bundle, long Offset, int CompressedLength)[] chunks)
    {
        var records = chunks.Select(c => new ChunkRecord(Hash256.Empty, c.Bundle, c.Offset, c.CompressedLength, 100, 0)).ToArray();
        using var ms = new MemoryStream();
        ChunkTableFormat.Write(ms, records, [Enumerable.Range(0, records.Length).ToArray()]);
        var table = ChunkTableFormat.Read(ms.ToArray(), records.Length, 1);
        int bundleCount = chunks.Length == 0 ? 1 : chunks.Max(c => c.Bundle) + 1;
        var manifest = new ReleaseManifest
        {
            SchemaVersion = ReleaseManifest.CurrentSchemaVersion,
            Managed = ManagedSet.Exact,
            Version = "1.0.0",
            BuildDate = DateTime.UnixEpoch,
            Chunking = ChunkingParameters.From("fastcdc-v1", ChunkingOptions.LargeFiles),
            ChunkTable = new ChunkTableRef(ReleaseLayout.ChunkTableFileName, ms.Length, new string('0', 64), records.Length, ms.Length),
            Bundles = Enumerable.Range(0, bundleCount).Select(b => new BundleRef(ReleaseLayout.BundlePath(b), 1L << 40)).ToArray(),
            Files = [new ReleaseFile { Path = "f.bin", Size = 0, Sha256 = new string('0', 64) }],
        };
        return new LoadedRelease(manifest, table, "versions/1.0.0/", new string('0', 64));
    }

    [Fact]
    public void Plan_MergesGapExactly64KiB()
    {
        var r = Release((0, 0, 100), (0, 100 + 64 * KiB, 50));
        var plan = BundleRangePlanner.Plan(r, [0, 1], new FetchPlannerOptions());
        var request = Assert.Single(plan.Requests);
        var span = Assert.Single(request.Spans);
        Assert.Equal(0, span.Offset);
        Assert.Equal(100 + 64 * KiB + 50, span.Length);
        Assert.Equal([0, 1], span.ChunkIndices);
        Assert.Equal("versions/1.0.0/bundles/0000.cfb", request.Path);
    }

    [Fact]
    public void Plan_SplitsGap64KiBPlus1()
    {
        var r = Release((0, 0, 100), (0, 100 + 64 * KiB + 1, 50));
        var plan = BundleRangePlanner.Plan(r, [0, 1], new FetchPlannerOptions());
        Assert.Equal(2, plan.RequestCount);
        Assert.Equal([new ByteSpanView(0, 100), new ByteSpanView(100 + 64 * KiB + 1, 50)],
            plan.Requests.SelectMany(q => q.Spans).Select(s => new ByteSpanView(s.Offset, s.Length)));
    }

    [Fact]
    public void Plan_SplitsAtMaxSpan()
    {
        // Three adjacent 400-byte chunks; a 1000-byte span cap fits two.
        var r = Release((0, 0, 400), (0, 400, 400), (0, 800, 400));
        var plan = BundleRangePlanner.Plan(r, [0, 1, 2], new FetchPlannerOptions { MaxSpanBytes = 1000 });
        var spans = plan.Requests.SelectMany(q => q.Spans).ToArray();
        Assert.Equal(2, spans.Length);
        Assert.Equal((0, 800), (spans[0].Offset, spans[0].Length));
        Assert.Equal([0, 1], spans[0].ChunkIndices);
        Assert.Equal((800, 400), (spans[1].Offset, spans[1].Length));

        var exact = BundleRangePlanner.Plan(r, [0, 1, 2], new FetchPlannerOptions { MaxSpanBytes = 1200 });
        Assert.Single(exact.Requests.SelectMany(q => q.Spans));
    }

    /// <summary>A whole bundle of adjacent 64 KiB frames.</summary>
    private static LoadedRelease Contiguous(int totalMiB) =>
        Release(Enumerable.Range(0, totalMiB * 16).Select(i => (i / 1024, (long)(i % 1024) * 64 * KiB, 64 * KiB)).ToArray());

    [Theory]
    [InlineData(3, 1, 3)]       // small: one request
    [InlineData(48, 12, 4)]     // at least 4 MiB each
    [InlineData(192, 24, 8)]    // about 24 requests, so parallel downloads end together
    [InlineData(1024, 32, 32)]  // at most 32 MiB each
    public void Plan_RequestSizeFollowsTheDownload_AlsoWithMultiRange(int totalMiB, int requests, int largestMiB)
    {
        var r = Contiguous(totalMiB);
        foreach (var multiRange in new[] { false, true })
        {
            var plan = BundleRangePlanner.Plan(r, Enumerable.Range(0, totalMiB * 16), new FetchPlannerOptions { MultiRange = multiRange });
            Assert.Equal(requests, plan.RequestCount);
            Assert.Equal((long)largestMiB << 20, plan.Requests.Max(q => q.Spans.Sum(s => s.Length)));
            Assert.Equal((long)totalMiB << 20, plan.WireBytes);
        }
    }

    [Fact]
    public void Plan_DedupsIndices()
    {
        var r = Release((0, 0, 10), (0, 10, 20), (0, 30, 30), (0, 60, 40));
        var plan = BundleRangePlanner.Plan(r, [3, 3, 1], new FetchPlannerOptions());
        Assert.Equal(2, plan.ChunkCount);
        Assert.Equal(60, plan.CompressedBytes);
        Assert.Equal([1, 3], plan.Requests.SelectMany(q => q.Spans).SelectMany(s => s.ChunkIndices));
    }

    [Fact]
    public void Plan_NeverMergesAcrossBundles()
    {
        // Same offsets in two bundles, plus out-of-order input.
        var r = Release((1, 0, 100), (0, 0, 100), (0, 100, 100), (1, 100, 100));
        var plan = BundleRangePlanner.Plan(r, [3, 2, 1, 0], new FetchPlannerOptions { MultiRange = true });
        Assert.Equal(2, plan.RequestCount);
        Assert.Equal(0, plan.Requests[0].Bundle);
        Assert.Equal([1, 2], Assert.Single(plan.Requests[0].Spans).ChunkIndices);
        Assert.Equal(1, plan.Requests[1].Bundle);
        Assert.Equal("versions/1.0.0/bundles/0001.cfb", plan.Requests[1].Path);
        Assert.Equal([0, 3], Assert.Single(plan.Requests[1].Spans).ChunkIndices);
    }

    [Fact]
    public void Plan_MultiRange_PacksUpTo32()
    {
        // 70 chunks, each 1 KiB, separated by 100 KiB gaps: 70 spans in one bundle.
        var chunks = Enumerable.Range(0, 70).Select(i => (0, (long)i * 101 * KiB, KiB)).ToArray();
        var r = Release(chunks);
        var all = Enumerable.Range(0, 70);

        var multi = BundleRangePlanner.Plan(r, all, new FetchPlannerOptions { MultiRange = true });
        Assert.Equal([32, 32, 6], multi.Requests.Select(q => q.Spans.Count));

        var single = BundleRangePlanner.Plan(r, all, new FetchPlannerOptions());
        Assert.Equal(70, single.RequestCount);
        Assert.All(single.Requests, q => Assert.Single(q.Spans));

        // The request span cap (first span start to last span end) also closes a request.
        var capped = BundleRangePlanner.Plan(r, all, new FetchPlannerOptions { MultiRange = true, MaxRequestSpanBytes = 10 * 101 * KiB });
        Assert.All(capped.Requests, q => Assert.True(q.Spans[^1].Offset + q.Spans[^1].Length - q.Spans[0].Offset <= 10 * 101 * KiB));
        Assert.Equal(70, capped.Requests.Sum(q => q.Spans.Count));
        Assert.Equal(7, capped.RequestCount);
    }

    [Fact]
    public void Plan_WireBytes_IncludesGaps()
    {
        var r = Release((0, 0, 100), (0, 1100, 100), (0, 500_000, 10));
        var plan = BundleRangePlanner.Plan(r, [0, 1, 2], new FetchPlannerOptions());
        Assert.Equal(210, plan.CompressedBytes);
        Assert.Equal(1200 + 10, plan.WireBytes);
        Assert.Equal(3, plan.ChunkCount);
    }

    [Fact]
    public void Plan_Empty_ReturnsNoRequests()
    {
        var r = Release((0, 0, 100));
        var plan = BundleRangePlanner.Plan(r, [], new FetchPlannerOptions());
        Assert.Empty(plan.Requests);
        Assert.Equal(0, plan.RequestCount);
        Assert.Equal(0, plan.ChunkCount);
        Assert.Equal(0, plan.WireBytes);
    }

    [Fact]
    public void Plan_RejectsUnknownChunkIndex()
    {
        var r = Release((0, 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => BundleRangePlanner.Plan(r, [1], new FetchPlannerOptions()));
        Assert.Throws<ArgumentOutOfRangeException>(() => BundleRangePlanner.Plan(r, [-1], new FetchPlannerOptions()));
    }

    [Fact]
    public void Plan_RejectsNonPositiveSpanLimits()
    {
        var r = Release((0, 0, 100));
        foreach (var bad in new[] { 0L, -1L })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => BundleRangePlanner.Plan(r, [0], new FetchPlannerOptions { MaxSpanBytes = bad }));
            Assert.Throws<ArgumentOutOfRangeException>(() => BundleRangePlanner.Plan(r, [0], new FetchPlannerOptions { MaxRequestSpanBytes = bad }));
        }
    }

    private readonly record struct ByteSpanView(long Offset, long Length);
}
