using System.Diagnostics;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;
using static ChunkFerry.Tests.Fetch.ChunkFetcherTests;

namespace ChunkFerry.Tests.Storage;

public sealed class HttpIdleTimeoutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan ShortIdle = TimeSpan.FromMilliseconds(300);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-idle-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _data;

    public HttpIdleTimeoutTests()
    {
        Directory.CreateDirectory(_root);
        _data = new byte[4_000];
        new Random(7).NextBytes(_data);
        File.WriteAllBytes(Path.Combine(_root, "f.bin"), _data);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static HttpStorageProvider InProcess(FakeCdn cdn, TimeSpan idle, bool multi = false) =>
        new(new HttpClient(new FakeCdnHandler(cdn)) { BaseAddress = new Uri("http://cdn.test/") }, multi) { IdleTimeout = idle };

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static void AssertIdleTimeout(Exception ex)
    {
        Assert.IsType<TaskCanceledException>(ex);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.True(RetryPolicy.IsTransient(ex, CancellationToken.None));
    }

    [Fact]
    public async Task GetRange_StallsMidBody_FailsAsTransientTimeout()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange) { Faults = (_, _) => new CdnFault.StallAfter(100) };
        using var provider = InProcess(cdn, ShortIdle);

        await using var body = await provider.GetRangeAsync("f.bin", 0, 1_000, Ct);
        var ex = await Record.ExceptionAsync(() => ReadAllAsync(body, Ct));

        AssertIdleTimeout(ex!);
    }

    [Fact]
    public async Task Get_StallsMidBody_OverRealSocket_FailsAsTransientTimeout()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange) { Faults = (_, _) => new CdnFault.StallAfter(100) };
        await using var host = new LoopbackCdnHost(cdn);
        using var provider = new HttpStorageProvider(host.BaseUrl) { IdleTimeout = ShortIdle };

        var sw = Stopwatch.StartNew();
        var ex = await Record.ExceptionAsync(async () =>
        {
            await using var body = await provider.GetAsync("f.bin", Ct);
            await ReadAllAsync(body, Ct);
        });

        AssertIdleTimeout(ex!);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task GetRanges_MultipartStallsMidBody_FailsAsTransientTimeout()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRange) { Faults = (_, _) => new CdnFault.StallAfter(150) };
        using var provider = InProcess(cdn, ShortIdle, multi: true);

        var ex = await Record.ExceptionAsync(() =>
            RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", [new ByteRange(0, 100), new ByteRange(2_000, 500)], Ct)));

        AssertIdleTimeout(ex!);
    }

    [Fact]
    public async Task NoResponseHeaders_FailsAsTransientTimeout()
    {
        using var provider = new HttpStorageProvider(
            new HttpClient(new HangingHandler()) { BaseAddress = new Uri("http://cdn.test/") }) { IdleTimeout = ShortIdle };

        var ex = await Record.ExceptionAsync(() => provider.GetRangeAsync("f.bin", 0, 10, Ct));

        AssertIdleTimeout(ex!);
    }

    [Fact]
    public async Task SlowButProgressingBody_IsNotCutOff()
    {
        // 4000 bytes, 250 per write, 200 ms apart: at least 3 s in total, longer than the idle timeout. The timeout is ten
        // times the gap, so a busy test machine does not look like a stall.
        var idle = TimeSpan.FromSeconds(2);
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange) { Faults = (_, _) => new CdnFault.Trickle(250, TimeSpan.FromMilliseconds(200)) };
        await using var host = new LoopbackCdnHost(cdn);
        using var provider = new HttpStorageProvider(host.BaseUrl) { IdleTimeout = idle };

        var sw = Stopwatch.StartNew();
        await using var body = await provider.GetAsync("f.bin", Ct);
        Assert.Equal(_data, await ReadAllAsync(body, Ct));
        Assert.True(sw.Elapsed > idle, $"took only {sw.Elapsed}: the test proves nothing");
    }

    [Fact]
    public async Task CallerCancellation_DuringStalledBody_ThrowsPromptly_AndIsNotTransient()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange) { Faults = (_, _) => new CdnFault.StallAfter(100) };
        using var provider = InProcess(cdn, TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource();

        await using var body = await provider.GetRangeAsync("f.bin", 0, 1_000, cts.Token);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));
        var sw = Stopwatch.StartNew();
        var ex = await Record.ExceptionAsync(() => ReadAllAsync(body, cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<TimeoutException>(ex!.InnerException);
        Assert.False(RetryPolicy.IsTransient(ex, cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task CallerCancellation_WhileWaitingForHeaders_IsNotATimeout()
    {
        using var provider = new HttpStorageProvider(
            new HttpClient(new HangingHandler()) { BaseAddress = new Uri("http://cdn.test/") }) { IdleTimeout = TimeSpan.FromMinutes(5) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var ex = await Record.ExceptionAsync(() => provider.GetAsync("f.bin", cts.Token));

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.IsNotType<TimeoutException>(ex!.InnerException);
        Assert.False(RetryPolicy.IsTransient(ex, cts.Token));
    }

    [Fact]
    public async Task StalledEveryTime_IsRetried_ThenFailsWithTimeout()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange) { Faults = (_, _) => new CdnFault.StallAfter(100) };
        using var provider = InProcess(cdn, ShortIdle);
        var retry = new RetryPolicy { MaxAttempts = 3, Delay = (_, _) => Task.CompletedTask };

        var ex = await Record.ExceptionAsync(() =>
            retry.ExecuteAsync(token => CappedRead.ReadAsync(provider, "f.bin", 1 << 20, token), CancellationToken.None));

        AssertIdleTimeout(ex!);
        Assert.Equal(3, cdn.Requests.Count);
    }

    [Fact]
    public async Task ChunkFetcher_StalledBundle_IsRefetchedAndDelivered()
    {
        using var fx = new ReleaseFixture(CdnRangeMode.SingleRange);
        fx.Tree.Add("a.bin", TestTrees.Random(40_000, 1));
        await fx.BuildAsync();
        var release = await ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0",
            UnsignedManifestVerifier.Instance, CancellationToken.None);
        var all = Enumerable.Range(0, release.Chunks.Chunks.Count).ToArray();
        var plan = BundleRangePlanner.Plan(release, all, new FetchPlannerOptions());
        var bundleHits = 0;
        fx.Cdn.Faults = (req, _) => req.Path.Contains("/bundles/", StringComparison.Ordinal) && Interlocked.Increment(ref bundleHits) == 1
            ? new CdnFault.StallAfter(plan.WireBytes / 2) : null;
        using var client = new HttpClient(new FakeCdnHandler(fx.Cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new HttpStorageProvider(client) { IdleTimeout = ShortIdle };
        var sink = new RecordingSink(release);

        var result = await new ChunkFetcher(storage, new ChunkFetcherOptions { Retry = new RetryPolicy { Delay = (_, _) => Task.CompletedTask } })
            .FetchAsync(release, plan, sink, CancellationToken.None);

        Assert.Empty(result.Undelivered);
        Assert.Equal(all, result.Delivered.Order());
        Assert.Equal(2, bundleHits);
    }

    [Fact]
    public void IdleTimeout_RejectsNonPositive_AcceptsInfinite()
    {
        var uri = new Uri("http://cdn.test/");
        Assert.Throws<ArgumentOutOfRangeException>(() => new HttpStorageProvider(uri) { IdleTimeout = TimeSpan.Zero });
        using var provider = new HttpStorageProvider(uri) { IdleTimeout = Timeout.InfiniteTimeSpan };
        Assert.Equal(Timeout.InfiniteTimeSpan, provider.IdleTimeout);
        using var defaults = new HttpStorageProvider(uri);
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.IdleTimeout);
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }
    }
}
