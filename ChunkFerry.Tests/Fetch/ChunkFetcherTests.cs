using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Fetch;

public sealed class ChunkFetcherTests
{
    /// <summary>Records every delivery and checks the bytes against the chunk table.</summary>
    internal sealed class RecordingSink(LoadedRelease release) : IChunkSink
    {
        public readonly ConcurrentDictionary<int, int> Calls = new();
        public readonly ConcurrentDictionary<int, byte[]> Data = new();

        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Assert.True(SHA256.HashData(data.Span).AsSpan().SequenceEqual(release.Chunks.Chunks[chunkIndex].Hash.ToByteArray()));
            Calls.AddOrUpdate(chunkIndex, 1, (_, n) => n + 1);
            Data[chunkIndex] = data.ToArray();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>One attempt, so failure tests neither sleep through backoff nor see extra requests.</summary>
    private static readonly ChunkFerry.SDK.Net.RetryPolicy NoRetry = new() { MaxAttempts = 1 };

    private static Task<LoadedRelease> LoadAsync(IStorageProvider storage, string version = "1.0.0") =>
        ManifestLoader.LoadAsync(storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, CancellationToken.None);

    private static IEnumerable<int> AllChunks(LoadedRelease r) => Enumerable.Range(0, r.Chunks.Chunks.Count);

    private static IEnumerable<int> EveryOtherChunk(LoadedRelease r) => AllChunks(r).Where(i => i % 2 == 0);

    private static async Task<LoadedRelease> BuildAndLoadAsync(ReleaseFixture fx, IStorageProvider? storage = null)
    {
        fx.Tree.Add("a.bin", TestTrees.Random(40_000, 1));
        fx.Tree.Add("d/b.bin", TestTrees.Random(20_000, 2));
        await fx.BuildAsync();
        return await LoadAsync(storage ?? fx.Storage);
    }

    private static IEnumerable<CdnRequest> BundleRequests(FakeCdn cdn) =>
        cdn.Requests.Where(r => r.Path.StartsWith("versions/1.0.0/bundles/", StringComparison.Ordinal));

    [Fact]
    public async Task Fetch_DeliversEachChunkOnce()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var shared = TestTrees.Random(30_000, 7);
        fx.Tree.Add("one.bin", shared);
        fx.Tree.Add("x/two.bin", shared);
        fx.Tree.Add("x/y/three.bin", shared);
        fx.Tree.Add("other.bin", TestTrees.Random(10_000, 8));
        await fx.BuildAsync();
        var release = await LoadAsync(fx.Storage);

        var wanted = new List<int>();
        for (int f = 0; f < release.Chunks.FileCount; f++)
            wanted.AddRange(release.Chunks.GetFileChunks(f).ToArray());
        Assert.True(wanted.Count > wanted.Distinct().Count());

        var plan = BundleRangePlanner.Plan(release, wanted, new FetchPlannerOptions { MultiRange = true });
        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Empty(result.Warnings);
        Assert.Equal(wanted.Distinct().Order(), result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        Assert.Equal(wanted.Distinct().Count(), sink.Calls.Count);
        Assert.Equal(plan.WireBytes, result.BytesReceived);
    }

    [Fact]
    public async Task Fetch_CorruptBundleByte_ChunkUndelivered_OthersDelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);

        // Random data stores as raw zstd blocks: flipping the frame's last byte still decodes, to the wrong bytes.
        const int victim = 5;
        var rec = release.Chunks.Chunks[victim];
        var bundleFile = Path.Combine(fx.VersionDirectory("1.0.0"), release.Manifest.Bundles[rec.Bundle].Path);
        var bytes = File.ReadAllBytes(bundleFile);
        bytes[rec.Offset + rec.CompressedLength - 1] ^= 0xFF;
        File.WriteAllBytes(bundleFile, bytes);

        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });
        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, sink, CancellationToken.None);

        var (index, error) = Assert.Single(result.Undelivered);
        Assert.Equal(victim, index);
        Assert.Equal(victim, Assert.IsType<ChunkIntegrityException>(error).ChunkIndex);
        Assert.Equal(release.Chunks.Chunks.Count - 1, result.Delivered.Count);
        Assert.False(sink.Calls.ContainsKey(victim));
    }

    [Fact]
    public async Task Fetch_MalformedFrame_IsInvalidData_ChunkUndelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);

        const int victim = 3;
        var rec = release.Chunks.Chunks[victim];
        var bundleFile = Path.Combine(fx.VersionDirectory("1.0.0"), release.Manifest.Bundles[rec.Bundle].Path);
        var bytes = File.ReadAllBytes(bundleFile);
        bytes[rec.Offset] ^= 0xFF; // zstd magic
        File.WriteAllBytes(bundleFile, bytes);

        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        var (index, error) = Assert.Single(result.Undelivered);
        Assert.Equal(victim, index);
        Assert.IsType<InvalidDataException>(error);
        Assert.Equal(release.Chunks.Chunks.Count - 1, result.Delivered.Count);
    }

    [Fact]
    public async Task Fetch_TruncatedResponse_RemainingChunksUndelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions());
        Assert.Single(plan.Requests);

        long cut = plan.WireBytes / 2;
        fx.Cdn.Faults = (req, _) => req.Path.Contains("/bundles/") ? new CdnFault.TruncateAfter(cut) : null;
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.NotEmpty(result.Delivered);
        Assert.NotEmpty(result.Undelivered);
        Assert.Equal(AllChunks(release), result.Delivered.Concat(result.Undelivered.Keys).Order());
        Assert.All(result.Delivered, i => Assert.True(release.Chunks.Chunks[i].Offset + release.Chunks.Chunks[i].CompressedLength <= cut));
        Assert.All(result.Undelivered.Values, e => Assert.IsAssignableFrom<IOException>(e));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Fetch_CoalescingServer_AllDelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRangeCoalescing);
        var release = await BuildAndLoadAsync(fx);
        // MaxGap 0 and every other chunk: many small-gap spans per request, which the server merges and reverses.
        var wanted = EveryOtherChunk(release).ToArray();
        var plan = BundleRangePlanner.Plan(release, wanted, new FetchPlannerOptions { MultiRange = true, MaxGap = 0 });
        Assert.True(plan.Requests[0].Spans.Count > 1);

        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Empty(result.Warnings);
        Assert.Equal(wanted, result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
    }

    [Fact]
    public async Task Fetch_MultiRangeHostAnsweringFirstRangeOnly_FallsBackWithWarning()
    {
        // An S3-style host (answers a multi-range request with the first range only) that claims multi-range support.
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        using var client = new HttpClient(new FakeCdnHandler(fx.Cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new HttpStorageProvider(client, supportsMultiRange: true);
        var release = await BuildAndLoadAsync(fx, storage);

        var wanted = EveryOtherChunk(release).ToArray();
        var plan = BundleRangePlanner.Plan(release, wanted, new FetchPlannerOptions { MultiRange = true, MaxGap = 0, MaxRangesPerRequest = 4 });
        Assert.True(plan.RequestCount > 2);

        var sink = new RecordingSink(release);
        var fetcher = new ChunkFetcher(storage, new ChunkFetcherOptions { MaxConcurrentRequests = 1, Retry = NoRetry });
        var result = await fetcher.FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(wanted, result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("multirange-unsupported", warning.Code);

        // One multi-range attempt, then single-range requests only.
        var bundleRequests = BundleRequests(fx.Cdn).ToArray();
        Assert.True(bundleRequests[0].Ranges.Count > 1);
        Assert.All(bundleRequests.Skip(1), r => Assert.Single(r.Ranges));
    }

    [Fact]
    public async Task Fetch_MultiRangeHostAnswering200_FallsBackWithWarning()
    {
        // A host that ignores Range entirely: the fallback also gets 200s, so chunks fail (collected, not thrown).
        using var fx = new ReleaseFixture(CdnRangeMode.IgnoresRanges);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, EveryOtherChunk(release), new FetchPlannerOptions { MultiRange = true, MaxGap = 0 });

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { MaxConcurrentRequests = 1, Retry = NoRetry })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Equal("multirange-unsupported", Assert.Single(result.Warnings).Code);
        Assert.Empty(result.Delivered);
        Assert.Equal(EveryOtherChunk(release), result.Undelivered.Keys.Order());
        Assert.All(result.Undelivered.Values, e => Assert.IsType<RangeNotSatisfiedException>(e));
        Assert.All(BundleRequests(fx.Cdn).Skip(1), r => Assert.Single(r.Ranges));
    }

    [Fact]
    public async Task Fetch_SinkException_Propagates()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, new ThrowingSink(new InvalidOperationException("disk full")), CancellationToken.None));
        Assert.Equal("disk full", ex.Message);
    }

    [Fact]
    public async Task Fetch_SinkIOException_PropagatesRatherThanCountingAsNetworkFailure()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });

        await Assert.ThrowsAsync<IOException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, new ThrowingSink(new IOException("write failed")), CancellationToken.None));
    }

    [Fact]
    public async Task Fetch_CallerCancel_Throws()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });
        using var cts = new CancellationTokenSource();
        var sink = new CancellingSink(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, sink, cts.Token));
    }

    [Fact]
    public async Task Fetch_TimeoutWithoutCallerCancel_IsNetworkFailure()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions { MultiRange = true });

        var result = await new ChunkFetcher(new TimingOutStorage(fx.Storage), new ChunkFetcherOptions { Retry = NoRetry })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Empty(result.Delivered);
        Assert.Equal(AllChunks(release), result.Undelivered.Keys.Order());
        Assert.All(result.Undelivered.Values, e => Assert.IsType<TaskCanceledException>(e));
    }

    [Fact]
    public async Task Fetch_EmptyPlan_ReturnsEmptyResult()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, [], new FetchPlannerOptions());

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Empty(result.Delivered);
        Assert.Empty(result.Undelivered);
        Assert.Equal(0, result.BytesReceived);
        Assert.Empty(BundleRequests(fx.Cdn));
    }

    public enum Outcome { AllGood, CorruptFrame, UnexpectedDecodeFailure }

    [Theory]
    [InlineData(Outcome.AllGood)]
    [InlineData(Outcome.CorruptFrame)]
    [InlineData(Outcome.UnexpectedDecodeFailure)]
    public async Task Fetch_EveryPlannedChunk_EndsInExactlyOneOutcome(Outcome outcome)
    {
        using var fx = new ReleaseFixture(CdnRangeMode.MultiRange);
        var release = await BuildAndLoadAsync(fx);
        const int victim = 4;
        Type? expectedError = null;

        if (outcome == Outcome.CorruptFrame)
        {
            var rec = release.Chunks.Chunks[victim];
            var bundleFile = Path.Combine(fx.VersionDirectory("1.0.0"), release.Manifest.Bundles[rec.Bundle].Path);
            var bytes = File.ReadAllBytes(bundleFile);
            bytes[rec.Offset] ^= 0xFF;
            File.WriteAllBytes(bundleFile, bytes);
            expectedError = typeof(InvalidDataException);
        }
        else if (outcome == Outcome.UnexpectedDecodeFailure)
        {
            // Test seam: a chunk table whose record slipped past validation with transform 1, so the codec throws
            // NotSupportedException, which is neither corrupt-data nor transport.
            var table = ReleaseMetadata.Decompress(
                File.ReadAllBytes(Path.Combine(fx.VersionDirectory("1.0.0"), "chunks.bin.zst")), ReleaseValidator.MaxChunkTableSize, "chunks");
            table[24 + victim * ChunkTableFormat.RecordSize + 52] = 1;
            release = release with
            {
                Chunks = ChunkTableFormat.Read(table, release.Chunks.Chunks.Count, release.Chunks.FileCount),
            };
            expectedError = typeof(NotSupportedException);
        }

        var planned = EveryOtherChunk(release).Append(victim).Distinct().Order().ToArray();
        var plan = BundleRangePlanner.Plan(release, planned, new FetchPlannerOptions { MultiRange = true });
        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = NoRetry }).FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Delivered.Intersect(result.Undelivered.Keys));
        Assert.Equal(planned, result.Delivered.Concat(result.Undelivered.Keys).Order());
        Assert.Equal(sink.Calls.Keys.Order(), result.Delivered.Order());
        if (expectedError is null)
        {
            Assert.Empty(result.Undelivered);
        }
        else
        {
            var (index, error) = Assert.Single(result.Undelivered);
            Assert.Equal(victim, index);
            Assert.IsType(expectedError, error);
        }
    }

    [Fact]
    public async Task Fetch_ConcurrentMultiRangeFallback_RecordsExactlyOneWarning()
    {
        // S3-style host (first range only) claiming multi-range; several workers hit it at once.
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        using var client = new HttpClient(new FakeCdnHandler(fx.Cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new HttpStorageProvider(client, supportsMultiRange: true);
        var release = await BuildAndLoadAsync(fx, storage);

        var wanted = EveryOtherChunk(release).ToArray();
        var plan = BundleRangePlanner.Plan(release, wanted, new FetchPlannerOptions { MultiRange = true, MaxGap = 0, MaxRangesPerRequest = 2 });
        Assert.True(plan.RequestCount >= 8);

        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(storage, new ChunkFetcherOptions { MaxConcurrentRequests = 8, Retry = NoRetry })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(wanted, result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        Assert.Equal(FetchWarning.MultiRangeUnsupported, Assert.Single(result.Warnings).Code);
    }

    [Fact]
    public async Task Fetch_PartEndingMidFrame_LeavesThatChunkUndelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, AllChunks(release), new FetchPlannerOptions());
        var span = Assert.Single(Assert.Single(plan.Requests).Spans);
        int last = span.ChunkIndices[^1];
        int cut = release.Chunks.Chunks[last].CompressedLength / 2;

        var sink = new RecordingSink(release);
        var result = await new ChunkFetcher(new ShortPartStorage(fx.Storage, cut), new ChunkFetcherOptions { Retry = NoRetry })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        var (index, error) = Assert.Single(result.Undelivered);
        Assert.Equal(last, index);
        Assert.IsType<IOException>(error);
        Assert.False(sink.Calls.ContainsKey(last));
        Assert.Equal(AllChunks(release).Where(i => i != last), result.Delivered.Order());
    }

    /// <summary>A host whose (well-formed) part stops <paramref name="cut"/> bytes before the requested end.</summary>
    private sealed class ShortPartStorage(IStorageProvider inner, long cut) : IStorageProvider
    {
        public bool SupportsMultiRange => false;
        public Uri BaseUrl => inner.BaseUrl;
        public Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default) => inner.GetAsync(path, cancellationToken);
        public Task<Stream> GetRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(path, offset, length, cancellationToken);

        public IAsyncEnumerable<RangePart> GetRangesAsync(string path, IReadOnlyList<ByteRange> ranges, CancellationToken cancellationToken = default) =>
            inner.GetRangesAsync(path, ranges.Select(r => new ByteRange(r.Offset, r.Length - cut)).ToArray(), cancellationToken);
    }

    private sealed class ThrowingSink(Exception toThrow) : IChunkSink
    {
        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct) => throw toThrow;
    }

    private sealed class CancellingSink(CancellationTokenSource cts) : IChunkSink
    {
        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            cts.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Behaves like an HttpClient timeout: TaskCanceledException while the caller's token is not cancelled.</summary>
    private sealed class TimingOutStorage(IStorageProvider inner) : IStorageProvider
    {
        public bool SupportsMultiRange => inner.SupportsMultiRange;
        public Uri BaseUrl => inner.BaseUrl;
        public Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default) => inner.GetAsync(path, cancellationToken);
        public Task<Stream> GetRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
            inner.GetRangeAsync(path, offset, length, cancellationToken);

        public async IAsyncEnumerable<RangePart> GetRangesAsync(string path, IReadOnlyList<ByteRange> ranges,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }
}
