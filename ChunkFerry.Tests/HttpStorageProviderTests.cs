using System.Net;
using System.Net.Http.Headers;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests;

public class HttpStorageProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class TrackingContent(byte[] bytes) : ByteArrayContent(bytes)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static HttpStorageProvider Create(FakeHandler handler, string baseUrl = "https://cdn/x/")
        => new(new HttpClient(handler) { BaseAddress = new Uri(baseUrl) });

    private static HttpResponseMessage Partial(byte[] body, long from, long to, long total)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, total);
        return response;
    }

    [Fact]
    public async Task GetRange_Throws_On200()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) });
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => provider.GetRangeAsync("f.bin", 10, 10, Ct));
    }

    [Fact]
    public async Task GetRange_Throws_OnContentRangeMismatch()
    {
        var handler = new FakeHandler(_ => Partial(new byte[10], 0, 9, 100));
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => provider.GetRangeAsync("f.bin", 10, 10, Ct));
    }

    [Fact]
    public async Task GetRange_Throws_OnLengthMismatch()
    {
        var handler = new FakeHandler(_ => Partial(new byte[5], 10, 19, 100));
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => provider.GetRangeAsync("f.bin", 10, 10, Ct));
    }

    [Fact]
    public async Task GetRange_Returns_Exact206Body()
    {
        var body = Enumerable.Range(0, 10).Select(i => (byte)(i + 1)).ToArray();
        var handler = new FakeHandler(_ => Partial(body, 10, 19, 100));
        using var provider = Create(handler);

        await using var stream = await provider.GetRangeAsync("f.bin", 10, 10, Ct);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, Ct);

        Assert.Equal(body, ms.ToArray());
        var request = Assert.Single(handler.Requests);
        Assert.Equal(10, request.Headers.Range!.Ranges.Single().From);
        Assert.Equal(19, request.Headers.Range!.Ranges.Single().To);
        Assert.Contains(request.Headers.AcceptEncoding, e => e.Value == "identity");
    }

    [Fact]
    public async Task GetRanges_Throws_On200_WhenSequential()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) });
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", new[] { new ByteRange(0, 10), new ByteRange(20, 10) }, Ct)));
    }

    [Theory]
    [InlineData("https://cdn/x/sig-1.6")]
    [InlineData("https://cdn/x/sig-1.6/")]
    public async Task BaseUrl_WithoutTrailingSlash_ResolvesUnderLastSegment(string baseUrl)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1]) });
        using var provider = Create(handler, baseUrl);

        (await provider.GetAsync("manifest.json", Ct)).Dispose();
        (await provider.GetAsync("/manifest.json", Ct)).Dispose();

        Assert.Equal("https://cdn/x/sig-1.6/", provider.BaseUrl.ToString());
        Assert.All(handler.Requests, r => Assert.Equal("https://cdn/x/sig-1.6/manifest.json", r.RequestUri!.ToString()));
    }

    [Fact]
    public async Task Get_DisposesResponse_WhenStreamDisposed()
    {
        var content = new TrackingContent(new byte[4]);
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var provider = Create(handler);

        var stream = await provider.GetAsync("manifest.json", Ct);
        Assert.False(content.Disposed);
        await stream.DisposeAsync();

        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task GetRange_DisposesResponse_OnRejection()
    {
        var content = new TrackingContent(new byte[4]);
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => provider.GetRangeAsync("f.bin", 0, 4, Ct));

        Assert.True(content.Disposed);
    }

    private static HttpResponseMessage Multipart(params (long From, long To, string? RangeOverride, byte[] Body)[] parts)
    {
        const string boundary = "BOUNDARY";
        using var ms = new MemoryStream();
        void W(string t) => ms.Write(System.Text.Encoding.ASCII.GetBytes(t));
        foreach (var part in parts)
        {
            W($"--{boundary}\r\nContent-Type: application/octet-stream\r\n");
            W($"Content-Range: {part.RangeOverride ?? $"bytes {part.From}-{part.To}/100"}\r\n\r\n");
            ms.Write(part.Body);
            W("\r\n");
        }
        W($"--{boundary}--\r\n");

        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(ms.ToArray()) };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/byteranges; boundary={boundary}");
        return response;
    }

    private static async Task<byte[]> ReadAll(Stream s)
    {
        await using var _ = s;
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static readonly ByteRange[] TwoRanges = { new(0, 4), new(20, 4) };

    private static HttpStorageProvider CreateMulti(FakeHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://cdn/x/") }, supportsMultiRange: true);

    [Fact]
    public async Task GetRanges_Multipart_MapsOutOfOrderPartsByAbsoluteOffset()
    {
        var handler = new FakeHandler(_ => Multipart(
            (20, 23, null, new byte[] { 9, 9, 9, 9 }),
            (0, 3, null, new byte[] { 1, 2, 3, 4 })));
        using var provider = CreateMulti(handler);

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct));

        Assert.Single(handler.Requests);
        Assert.Equal(20L, parts[0].Offset);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, parts[0].Data);
        Assert.Equal(0L, parts[1].Offset);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, parts[1].Data);
    }

    [Fact]
    public async Task GetRanges_Multipart_AcceptsOneMergedPartIncludingTheGap()
    {
        var merged = Enumerable.Range(0, 24).Select(i => (byte)i).ToArray();
        var handler = new FakeHandler(_ => Multipart((0, 23, null, merged)));
        using var provider = CreateMulti(handler);

        var parts = await RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct));

        var part = Assert.Single(parts);
        Assert.Equal(merged, part.Data);
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnPartOutsideRequestedSpans()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 3, null, new byte[4]),
            (200000, 200003, null, new byte[4])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnMissingPart()
    {
        var handler = new FakeHandler(_ => Multipart((0, 3, null, new byte[4])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnShortPartBody()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 3, null, new byte[4]),
            (20, 23, null, new byte[2])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnMalformedPartContentRange()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 3, null, new byte[4]),
            (20, 23, "bytes nonsense", new byte[4])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Throws_On200_ForMultiRangeRequest()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) });
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetRanges_NonMultipart206_MissingARange_Throws()
    {
        var handler = new FakeHandler(_ => Partial(new byte[4], 0, 3, 100)); // S3-like: first range only
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnContentEncodingGzip()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = Multipart((0, 3, null, new byte[4]), (20, 23, null, new byte[4]));
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnOverflowingContentRangeAfterValidParts()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 3, null, new byte[4]),
            (20, 23, null, new byte[4]),
            (0, 0, "bytes 9223372036854775807-9223372036854775807/*", new byte[1])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Single206_Throws_OnOverflowingContentRange()
    {
        var handler = new FakeHandler(_ => Partial(new byte[1], long.MaxValue, long.MaxValue, long.MaxValue));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnMorePartsThanRanges()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 0, null, new byte[1]),
            (1, 1, null, new byte[1]),
            (2, 2, null, new byte[1])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Multipart_Throws_OnOverlappingParts()
    {
        var handler = new FakeHandler(_ => Multipart(
            (0, 3, null, new byte[4]),
            (2, 5, null, new byte[4])));
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", TwoRanges, Ct)));
    }

    [Fact]
    public async Task GetRanges_Single206_Throws_OnTrailingBytesBeyondContentRange()
    {
        var handler = new FakeHandler(_ =>
        {
            var r = Partial(new byte[10], 0, 3, 100); // 10 bytes behind a 4-byte Content-Range
            r.Content.Headers.ContentLength = null;
            return r;
        });
        using var provider = CreateMulti(handler);

        await Assert.ThrowsAnyAsync<IOException>(
            () => RangePartCollector.CollectAsync(provider.GetRangesAsync("f.bin", new[] { new ByteRange(0, 4), new ByteRange(2, 2) }, Ct)));
    }

    [Fact]
    public async Task GetRanges_AbandoningEnumeration_DisposesTheResponse()
    {
        var source = Multipart((0, 3, null, new byte[4]), (20, 23, null, new byte[4]));
        var content = new TrackingContent(await source.Content.ReadAsByteArrayAsync(Ct));
        foreach (var h in source.Content.Headers) content.Headers.TryAddWithoutValidation(h.Key, h.Value);
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        using var provider = CreateMulti(handler);

        await using (var e = provider.GetRangesAsync("f.bin", TwoRanges, Ct).GetAsyncEnumerator(Ct))
        {
            Assert.True(await e.MoveNextAsync());
            Assert.False(content.Disposed);
        }

        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Get_Throws_OnContentEncodingGzip()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4]) };
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        using var provider = Create(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetAsync("manifest.json", Ct));
    }

    [Fact]
    public async Task Get_Allows_IdentityContentEncoding()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4]) };
            response.Content.Headers.ContentEncoding.Add("identity");
            return response;
        });
        using var provider = Create(handler);

        (await provider.GetAsync("manifest.json", Ct)).Dispose();
    }

    [Fact]
    public async Task GetRange_Throws_OnContentEncodingGzip()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = Partial(new byte[10], 10, 19, 100);
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        using var provider = Create(handler);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => provider.GetRangeAsync("f.bin", 10, 10, Ct));
    }

    [Theory]
    [InlineData("https://evil.example/x.bin")]
    [InlineData("//evil.example/x.bin")]
    [InlineData("%2e%2e/%2e%2e/x")]
    [InlineData("a#b.mul")]
    [InlineData("a?b=1")]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("C:/x")]
    public async Task Get_RejectsPathsThatCouldLeaveTheBase(string path)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1]) });
        using var provider = Create(handler);

        await Assert.ThrowsAnyAsync<FormatException>(() => provider.GetAsync(path, Ct));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Get_EscapesSegmentsAndStaysUnderBase()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1]) });
        using var provider = Create(handler);

        (await provider.GetAsync("/dir/my file+1.bin", Ct)).Dispose();

        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.Equal("https://cdn/x/dir/my%20file%2B1.bin", uri.AbsoluteUri);
    }
}
