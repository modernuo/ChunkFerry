using System.Net;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;
using static ChunkFerry.Tests.Fetch.ChunkFetcherTests;

namespace ChunkFerry.Tests.Fetch;

public sealed class ChunkFetcherRetryTests
{
    private sealed class Delays
    {
        public readonly List<TimeSpan> Recorded = new();
        public RetryPolicy Policy => new()
        {
            Jitter = () => 1,
            Delay = (d, _) => { lock (Recorded) Recorded.Add(d); return Task.CompletedTask; },
        };
    }

    private static async Task<LoadedRelease> BuildAndLoadAsync(ReleaseFixture fx)
    {
        fx.Tree.Add("a.bin", TestTrees.Random(40_000, 1));
        fx.Tree.Add("d/b.bin", TestTrees.Random(20_000, 2));
        await fx.BuildAsync();
        return await ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None);
    }

    private static IEnumerable<int> All(LoadedRelease r) => Enumerable.Range(0, r.Chunks.Chunks.Count);

    private static bool IsBundle(CdnRequest r) => r.Path.Contains("/bundles/", StringComparison.Ordinal);

    [Fact]
    public async Task Fetch_503Twice_ThenSucceeds_ThreeAttempts()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        int bundleHits = 0;
        fx.Cdn.Faults = (req, _) => IsBundle(req) && Interlocked.Increment(ref bundleHits) <= 2
            ? new CdnFault.Status(HttpStatusCode.ServiceUnavailable) : null;
        var delays = new Delays();
        var sink = new RecordingSink(release);

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(All(release), result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        Assert.Equal([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)], delays.Recorded);
        Assert.Equal(3, fx.Cdn.Requests.Count(IsBundle));
    }

    [Fact]
    public async Task Fetch_429RetryAfter_IsHonouredAndCapped()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        int hits = 0;
        fx.Cdn.Faults = (req, _) => IsBundle(req) && Interlocked.Increment(ref hits) <= 2
            ? new CdnFault.Status(HttpStatusCode.TooManyRequests, hits == 1 ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(10)) : null;
        var delays = new Delays();

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30)], delays.Recorded);
    }

    [Fact]
    public async Task Fetch_TruncatedMidRange_RetryRequestsOnlyRemainingChunks()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        Assert.Single(plan.Requests);
        long cut = plan.WireBytes / 2;
        fx.Cdn.Faults = (req, i) => IsBundle(req) && fx.Cdn.Requests.Count(IsBundle) == 1 ? new CdnFault.TruncateAfter(cut) : null;
        var delays = new Delays();
        var sink = new RecordingSink(release);

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(All(release), result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        var bundle = fx.Cdn.Requests.Where(IsBundle).ToArray();
        Assert.Equal(2, bundle.Length);
        var firstUndelivered = release.Chunks.Chunks.Where(c => c.Offset + c.CompressedLength > cut).Min(c => c.Offset);
        Assert.All(bundle[1].Ranges, r => Assert.True(r.Offset >= firstUndelivered));
        Assert.Single(delays.Recorded);
    }

    [Fact]
    public async Task Fetch_FiveFailures_ChunksUndelivered_NoSixthRequest()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        fx.Cdn.Faults = (req, _) => IsBundle(req) ? new CdnFault.Status(HttpStatusCode.BadGateway) : null;
        var delays = new Delays();

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Empty(result.Delivered);
        Assert.Equal(All(release), result.Undelivered.Keys.Order());
        Assert.All(result.Undelivered.Values, e => Assert.Equal(HttpStatusCode.BadGateway, Assert.IsType<TransientHttpException>(e).StatusCode));
        Assert.Equal(5, fx.Cdn.Requests.Count(IsBundle));
        Assert.Equal(4, delays.Recorded.Count);
    }

    [Fact]
    public async Task Fetch_EveryResponseCutShort_KeepsGoingWhileRoundsDeliver()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        Assert.Single(plan.Requests);
        // Every response dies after one or two chunks, so the single span needs more rounds than MaxAttempts.
        long cut = release.Chunks.Chunks.Max(c => c.CompressedLength);
        fx.Cdn.Faults = (req, _) => IsBundle(req) ? new CdnFault.TruncateAfter(cut) : null;
        var delays = new Delays();
        var sink = new RecordingSink(release);

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(All(release), result.Delivered.Order());
        Assert.All(sink.Calls.Values, n => Assert.Equal(1, n));
        Assert.True(fx.Cdn.Requests.Count(IsBundle) > new RetryPolicy().MaxAttempts);
        Assert.All(delays.Recorded, d => Assert.Equal(TimeSpan.FromMilliseconds(500), d)); // no growing backoff
    }

    [Fact]
    public async Task Fetch_ProgressThenNoneAtAll_StopsAfterMaxAttemptsWithoutProgress()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        long cut = release.Chunks.Chunks.Max(c => c.CompressedLength);
        int hits = 0;
        fx.Cdn.Faults = (req, _) => !IsBundle(req) ? null
            : Interlocked.Increment(ref hits) <= 3 ? new CdnFault.TruncateAfter(cut)
            : new CdnFault.Status(HttpStatusCode.BadGateway);

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = new Delays().Policy })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.NotEmpty(result.Delivered);
        Assert.NotEmpty(result.Undelivered);
        // The last delivering round is attempt 1 for the chunks still missing; four more follow.
        Assert.Equal(3 + 4, fx.Cdn.Requests.Count(IsBundle));
    }

    [Fact]
    public async Task Fetch_404_NotRetried()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        fx.Cdn.Faults = (req, _) => IsBundle(req) ? new CdnFault.Status(HttpStatusCode.NotFound) : null;
        var delays = new Delays();

        var result = await new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
            .FetchAsync(release, plan, new RecordingSink(release), CancellationToken.None);

        Assert.Equal(All(release), result.Undelivered.Keys.Order());
        Assert.All(result.Undelivered.Values, e => Assert.Equal(HttpStatusCode.NotFound, Assert.IsType<HttpRequestException>(e).StatusCode));
        Assert.Single(fx.Cdn.Requests, IsBundle);
        Assert.Empty(delays.Recorded);
    }

    [Fact]
    public async Task Fetch_UserCancellation_PropagatesImmediately_NoRetry()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        using var cts = new CancellationTokenSource();
        fx.Cdn.Faults = (req, _) => { if (IsBundle(req)) cts.Cancel(); return null; };
        var delays = new Delays();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
                .FetchAsync(release, plan, new RecordingSink(release), cts.Token));

        Assert.Single(fx.Cdn.Requests, IsBundle);
        Assert.Empty(delays.Recorded);
    }

    private sealed class ThrowingSink : IChunkSink
    {
        public int Calls;
        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Calls++;
            throw new IOException("disk full");
        }
    }

    [Fact]
    public async Task Fetch_SinkIOException_AbortsWithoutRetry()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        var delays = new Delays();
        var sink = new ThrowingSink();

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = delays.Policy })
                .FetchAsync(release, plan, sink, CancellationToken.None));

        Assert.Equal("disk full", ex.Message);
        Assert.Equal(1, sink.Calls);
        Assert.Empty(delays.Recorded);
    }

    [Fact]
    public async Task Fetch_CancelDuringBackoff_PropagatesPromptly_NoFurtherRequest()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        var release = await BuildAndLoadAsync(fx);
        var plan = BundleRangePlanner.Plan(release, All(release), new FetchPlannerOptions());
        fx.Cdn.Faults = (req, _) => IsBundle(req) ? new CdnFault.Status(HttpStatusCode.ServiceUnavailable) : null;
        using var cts = new CancellationTokenSource();
        var retry = new RetryPolicy
        {
            Delay = async (d, ct) => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); },
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ChunkFetcher(fx.Storage, new ChunkFetcherOptions { Retry = retry })
                .FetchAsync(release, plan, new RecordingSink(release), cts.Token));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Single(fx.Cdn.Requests, IsBundle);
    }
}
