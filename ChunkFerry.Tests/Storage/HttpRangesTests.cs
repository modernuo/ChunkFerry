using System.Net;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Storage;

public sealed class HttpRangesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-ranges-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _data;

    public HttpRangesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "bundles"));
        _data = new byte[200_000];
        new Random(42).NextBytes(_data);
        File.WriteAllBytes(Path.Combine(_root, "bundles", "b1.bin"), _data);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private HttpStorageProvider Provider(FakeCdn cdn, bool multi)
        => new(new HttpClient(new FakeCdnHandler(cdn)) { BaseAddress = new Uri("http://cdn.test/") }, multi);

    private static readonly ByteRange[] Three = { new(100, 50), new(5_000, 100), new(150_000, 10) };

    [Fact]
    public async Task GetRanges_SingleRangeProvider_IssuesOneRequestPerRange()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange);
        using var provider = Provider(cdn, multi: false);

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct));

        Assert.Equal(3, cdn.Requests.Count);
        Assert.Equal(Three.Select(r => r.Offset), parts.Select(p => p.Offset));
        RangePartCollector.AssertCovers(Three, parts, _data);
        Assert.Equal(160, cdn.BytesServed);
    }

    [Fact]
    public async Task GetRanges_MultiRange_OneRequest()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRange);
        using var provider = Provider(cdn, multi: true);

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct));

        Assert.Single(cdn.Requests);
        Assert.Equal(3, parts.Count);
        RangePartCollector.AssertCovers(Three, parts, _data);
        Assert.Equal(160, cdn.BytesServedUnder("bundles/"));
    }

    [Fact]
    public async Task GetRanges_CoalescingServer_PartsCoverRequestedRanges()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRangeCoalescing);
        using var provider = Provider(cdn, multi: true);
        // First two ranges are 500 bytes apart (merged, gap bytes included); the third stays separate.
        var ranges = new ByteRange[] { new(100, 50), new(650, 100), new(150_000, 10) };

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", ranges, Ct));

        Assert.Single(cdn.Requests);
        Assert.Equal(2, parts.Count);
        Assert.Equal(150_000, parts[0].Offset); // reversed order
        Assert.Equal(650, parts[1].Data.Length); // 100..749 including the gap
        RangePartCollector.AssertCovers(ranges, parts, _data);
    }

    [Fact]
    public async Task GetRanges_CoalescingServer_EverythingMerged_IsOneNonMultipart206()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRangeCoalescing);
        using var provider = Provider(cdn, multi: true);
        var ranges = new ByteRange[] { new(100, 50), new(650, 100) };

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", ranges, Ct));

        var part = Assert.Single(parts);
        Assert.Equal(100, part.Offset);
        RangePartCollector.AssertCovers(ranges, parts, _data);
    }

    [Fact]
    public async Task GetRanges_Throws_On200()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.IgnoresRanges);
        using var provider = Provider(cdn, multi: true);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct)));
    }

    [Fact]
    public async Task GetRanges_SingleRangeServer_AskedForMultiRange_ThrowsInsteadOfDroppingRanges()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange);
        using var provider = Provider(cdn, multi: true);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct)));
    }

    [Fact]
    public async Task GetRanges_Throws_WhenPartOutsideRequestedSpan()
    {
        // The server sends the right Content-Range framing but bytes that were never asked for.
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRange);
        using var provider = new HttpStorageProvider(
            new HttpClient(new RewritingHandler(cdn)) { BaseAddress = new Uri("http://cdn.test/") }, supportsMultiRange: true);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct)));
    }

    /// <summary>Asks the fake CDN for a different range than the provider requested.</summary>
    private sealed class RewritingHandler(FakeCdn cdn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100_000, 100_049);
            request.Headers.Range.Ranges.Add(new System.Net.Http.Headers.RangeItemHeaderValue(110_000, 110_099));
            return Task.FromResult(cdn.Handle(request));
        }
    }

    [Fact]
    public async Task GetRanges_Throws_OnTruncatedResponse()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRange) { Faults = (_, _) => new CdnFault.TruncateAfter(120) };
        using var provider = Provider(cdn, multi: true);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct)));
    }

    [Fact]
    public async Task Loopback_GzipContentEncoding_IsNotDecoded_AndRejected()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange)
        {
            Faults = (_, _) => new CdnFault.ContentEncodingGzip()
        };
        await using var host = new LoopbackCdnHost(cdn);
        using var provider = new HttpStorageProvider(host.BaseUrl);

        // The real SocketsHttpHandler left the response encoded (a decoded one would have no Content-Encoding header).
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetAsync("bundles/b1.bin", Ct));

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", [new ByteRange(10, 20)], Ct)));
    }

    [Fact]
    public async Task Loopback_MultiRange_RoundTripsOverRealSockets()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        using var provider = new HttpStorageProvider(host.BaseUrl, supportsMultiRange: true);

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", Three, Ct));

        Assert.Equal(3, parts.Count);
        RangePartCollector.AssertCovers(Three, parts, _data);
    }

    [Fact]
    public async Task Faults_StatusWithRetryAfter_SurfacesAsHttpError()
    {
        var cdn = new FakeCdn(_root, CdnRangeMode.SingleRange)
        {
            Faults = (_, i) => i == 0 ? new CdnFault.Status(HttpStatusCode.ServiceUnavailable, TimeSpan.FromSeconds(1)) : null
        };
        using var provider = Provider(cdn, multi: false);

        var ex = await Assert.ThrowsAsync<ChunkFerry.SDK.Net.TransientHttpException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("bundles/b1.bin", [new ByteRange(0, 10)], Ct)));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), ex.RetryAfter);
        Assert.Equal(0, cdn.BytesServed);
    }
}

public sealed class LocalRangesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-localranges-" + Guid.NewGuid().ToString("N"));

    public LocalRangesTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task GetRanges_YieldsExactSlices_AndRejectsRangePastEnd()
    {
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(Path.Combine(_root, "f.bin"), data);
        var provider = new LocalStorageProvider(_root);
        ByteRange[] ranges = [new(10, 5), new(900, 100)];

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", ranges, Ct));

        Assert.Equal(data[10..15], parts[0].Data);
        Assert.Equal(data[900..], parts[1].Data);
        await Assert.ThrowsAsync<EndOfStreamException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", [new ByteRange(990, 20)], Ct)));
    }
}
