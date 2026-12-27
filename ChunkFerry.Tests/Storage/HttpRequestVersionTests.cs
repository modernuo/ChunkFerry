using System.Net;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.Tests.Storage;

public sealed class HttpRequestVersionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CustomClient_RequestVersionAndPolicy_AreUsed()
    {
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://cdn.test/"),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var provider = new HttpStorageProvider(client, supportsMultiRange: true);

        await using (await provider.GetAsync("f.bin", Ct)) { }
        await using (await provider.GetRangeAsync("f.bin", 0, 4, Ct)) { }

        Assert.Equal(2, handler.Seen.Count);
        Assert.All(handler.Seen, s => Assert.Equal((HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact), s));
    }

    [Fact]
    public async Task CustomClient_WithDefaults_UsesHttp11()
    {
        var handler = new RecordingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://cdn.test/") };
        using var provider = new HttpStorageProvider(client);

        await using (await provider.GetAsync("f.bin", Ct)) { }

        Assert.Equal((HttpVersion.Version11, HttpVersionPolicy.RequestVersionOrLower), Assert.Single(handler.Seen));
    }

    [Fact]
    public void BuiltInClient_DoesNotCapConnections_BelowMaxConcurrentRequests()
    {
        var connections = 0;
        using var provider = new HttpStorageProvider(new Uri("https://cdn.test/"), false, h => connections = h.MaxConnectionsPerServer);

        Assert.Equal(int.MaxValue, connections);
    }

    [Fact]
    public async Task HeaderTimeout_DoesNotShowCredentialsFromTheUrl()
    {
        using var client = new HttpClient(new SigningHandler()) { BaseAddress = new Uri("https://cdn.test/") };
        using var provider = new HttpStorageProvider(client) { IdleTimeout = TimeSpan.FromMilliseconds(50) };

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetAsync("f.bin", Ct));

        Assert.Contains("https://cdn.test/f.bin", ex.ToString());
        Assert.DoesNotContain("secret", ex.ToString());
    }

    [Theory]
    [InlineData("/other.bin?sig=secret", "https://cdn.test/other.bin")]
    [InlineData("https://user:secret@cdn.test/other.bin?sig=secret#secret", "https://cdn.test/other.bin")]
    public async Task RefusedRedirect_DoesNotShowCredentialsFromTheUrl(string location, string shown)
    {
        using var client = new HttpClient(new RedirectingHandler(location)) { BaseAddress = new Uri("https://cdn.test/") };
        using var provider = new HttpStorageProvider(client);

        var ex = await Assert.ThrowsAsync<RedirectRefusedException>(() => provider.GetAsync("f.bin", Ct));

        Assert.Contains($"'{shown}'", ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(Version, HttpVersionPolicy)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.Version, request.VersionPolicy));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4]), RequestMessage = request };
            if (request.Headers.Range is not null)
            {
                response.StatusCode = HttpStatusCode.PartialContent;
                response.Content.Headers.ContentRange = new(0, 3, 4);
            }
            return Task.FromResult(response);
        }
    }

    /// <summary>Adds a signature to the URL, as docs/sdk-integration.md describes, then never answers.</summary>
    private sealed class SigningHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(request.RequestUri + "?sig=secret");
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class RedirectingHandler(string location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect) { RequestMessage = request };
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        }
    }
}
