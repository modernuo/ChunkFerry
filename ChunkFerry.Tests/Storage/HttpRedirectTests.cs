using System.Net;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Storage;

public sealed class HttpRedirectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Data = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

    private static ScriptedResponse ServeRange(string? range)
    {
        // "bytes=a-b"
        var spec = range!["bytes=".Length..].Split('-');
        var from = long.Parse(spec[0]);
        var to = long.Parse(spec[1]);
        return ScriptedResponse.Partial(Data[(int)from..(int)(to + 1)], from, Data.Length);
    }

    private static HttpStorageProvider Provider(Uri baseUrl) =>
        new(baseUrl, supportsMultiRange: false, ScriptedHttpServer.TrustTestCertificates);

    private static async Task<byte[]> ReadRangeAsync(HttpStorageProvider provider, long offset, long length)
    {
        await using var body = await provider.GetRangeAsync("f.bin", offset, length);
        using var ms = new MemoryStream();
        await body.CopyToAsync(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task SameSchemeRedirect_ToAnotherHost_IsFollowed_WithTheRange()
    {
        await using var target = new ScriptedHttpServer((_, range) => ServeRange(range));
        await using var origin = new ScriptedHttpServer((path, _) => ScriptedResponse.Redirect(new Uri(target.BaseUrl, path)));
        using var provider = Provider(origin.BaseUrl);

        Assert.Equal(Data[10..20], await ReadRangeAsync(provider, 10, 10));
        Assert.Single(target.Paths);
    }

    [Fact]
    public async Task HttpToHttpsRedirect_IsFollowed()
    {
        await using var target = new ScriptedHttpServer((_, range) => ServeRange(range), tls: true);
        await using var origin = new ScriptedHttpServer((path, _) => ScriptedResponse.Redirect(new Uri(target.BaseUrl, path), 301));
        using var provider = Provider(origin.BaseUrl);

        Assert.Equal(Data[0..5], await ReadRangeAsync(provider, 0, 5));
    }

    [Fact]
    public async Task HttpsToHttpRedirect_IsRefused_AndNotRetried()
    {
        await using var target = new ScriptedHttpServer((_, range) => ServeRange(range));
        await using var origin = new ScriptedHttpServer((path, _) => ScriptedResponse.Redirect(new Uri(target.BaseUrl, path)), tls: true);
        using var provider = Provider(origin.BaseUrl);

        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ReadRangeAsync(provider, 0, 5));

        Assert.IsType<RedirectRefusedException>(ex);
        Assert.False(RetryPolicy.IsTransient(ex, CancellationToken.None));
        Assert.Empty(target.Paths);
    }

    [Fact]
    public async Task RedirectLoop_StopsAtTheCap()
    {
        ScriptedHttpServer? self = null;
        await using var origin = new ScriptedHttpServer((path, _) => ScriptedResponse.Redirect(new Uri(self!.BaseUrl, path)));
        self = origin;
        using var provider = Provider(origin.BaseUrl);

        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => provider.GetAsync("f.bin", Ct));

        Assert.IsType<RedirectRefusedException>(ex);
        Assert.Equal(HttpStorageProvider.MaxRedirects + 1, origin.Paths.Count);
    }

    [Fact]
    public async Task RangeAnsweredWith200AfterRedirect_IsStillAnError()
    {
        await using var target = new ScriptedHttpServer((_, _) => ScriptedResponse.Ok(Data));
        await using var origin = new ScriptedHttpServer((path, _) => ScriptedResponse.Redirect(new Uri(target.BaseUrl, path)));
        using var provider = Provider(origin.BaseUrl);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(() => ReadRangeAsync(provider, 0, 5));
    }

    [Fact]
    public async Task CustomClient_ThatFollowedADowngrade_IsRefused()
    {
        using var client = new HttpClient(new DowngradingHandler()) { BaseAddress = new Uri("https://cdn.test/") };
        using var provider = new HttpStorageProvider(client);

        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => provider.GetAsync("f.bin", Ct));

        Assert.IsType<RedirectRefusedException>(ex);
    }

    /// <summary>Answers as if it had followed a redirect to plain HTTP.</summary>
    private sealed class DowngradingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri("http://cdn.test/f.bin");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data), RequestMessage = request });
        }
    }
}
