using System.Net;
using System.Text;
using System.Text.Json;
using ChunkFerry.CLI.Storage;

namespace ChunkFerry.CLI.Tests;

public class CloudflarePurgeClientTests
{
    private const string Zone = "023e105f4ecef8ad9ca31a8372d0c353";
    private const string Token = "cf-secret-token-0123456789";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Captured(HttpMethod Method, Uri Uri, string? Auth, string? ContentType, string Body);

    private sealed class FakeHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Captured(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType, body));
            return respond(Requests.Count - 1);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Ok() => Json(HttpStatusCode.OK, """{"success":true,"errors":[],"result":{"id":"x"}}""");

    private static HttpResponseMessage Failure(int code, string message) =>
        Json(HttpStatusCode.BadRequest, $$"""{"success":false,"errors":[{"code":{{code}},"message":"{{message}}"}]}""");

    private static CloudflarePurgeClient Client(FakeHandler handler) => new(Zone, Token, handler);

    [Fact]
    public async Task PurgeUrls_PostsFilesToZonePurgeEndpoint_WithBearerToken()
    {
        var handler = new FakeHandler(_ => Ok());
        using var client = Client(handler);

        var result = await client.PurgeUrlsAsync(["https://cdn.example.com/prod/channel.json"], Ct);

        Assert.True(result.Success);
        Assert.Equal(1, result.PurgedCount);
        Assert.Empty(result.Errors);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://api.cloudflare.com/client/v4/zones/{Zone}/purge_cache", request.Uri.ToString());
        Assert.Equal($"Bearer {Token}", request.Auth);
        Assert.Equal("application/json", request.ContentType);
        using var doc = JsonDocument.Parse(request.Body);
        var files = Assert.Single(doc.RootElement.EnumerateObject());
        Assert.Equal("files", files.Name);
        Assert.Equal(["https://cdn.example.com/prod/channel.json"], files.Value.EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Token_WithALineBreakAtItsEnd_IsAccepted()
    {
        using var client = new CloudflarePurgeClient("zone", "token\r\n", new HttpClientHandler());
    }

    [Fact]
    public async Task PurgeUrls_Empty_SendsNothing()
    {
        var handler = new FakeHandler(_ => Ok());
        using var client = Client(handler);

        var result = await client.PurgeUrlsAsync([], Ct);

        Assert.True(result.Success);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PurgeUrls_BatchesAtThirtyUrls()
    {
        var handler = new FakeHandler(_ => Ok());
        using var client = Client(handler);
        var urls = Enumerable.Range(0, 65).Select(i => $"https://cdn.example.com/f{i}").ToList();

        var result = await client.PurgeUrlsAsync(urls, Ct);

        Assert.True(result.Success);
        Assert.Equal(65, result.PurgedCount);
        var batches = handler.Requests.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("files")
            .EnumerateArray().Select(e => e.GetString()!).ToList()).ToList();
        Assert.Equal([30, 30, 5], batches.Select(b => b.Count));
        Assert.Equal(urls, batches.SelectMany(b => b));
    }

    [Fact]
    public async Task PurgeUrls_FailedBatch_ReportsCloudflareErrors_CountsOnlyPurged()
    {
        var handler = new FakeHandler(i => i == 1 ? Failure(1012, "Request must contain one of files") : Ok());
        using var client = Client(handler);
        var urls = Enumerable.Range(0, 45).Select(i => $"https://cdn.example.com/f{i}");

        var result = await client.PurgeUrlsAsync(urls, Ct);

        Assert.False(result.Success);
        Assert.Equal(30, result.PurgedCount);
        Assert.Equal(["Request must contain one of files"], result.Errors);
    }

    public static TheoryData<HttpStatusCode, string, string> NonJsonResponses => new()
    {
        { HttpStatusCode.BadGateway, "<html><body>502 Bad Gateway</body></html>", "HTTP 502" },
        { HttpStatusCode.Unauthorized, "", "HTTP 401" },
        { HttpStatusCode.Forbidden, """{"success":false,"errors":[]}""", "HTTP 403" },
        { HttpStatusCode.InternalServerError, """{"success":true}""", "HTTP 500" },
    };

    [Theory]
    [MemberData(nameof(NonJsonResponses))]
    public async Task PurgeUrls_NonJsonOrUnexplainedFailure_IsAnErrorNotAnException(HttpStatusCode status, string body, string expected)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        using var client = Client(handler);

        var result = await client.PurgeUrlsAsync(["https://cdn.example.com/a"], Ct);

        Assert.False(result.Success);
        Assert.Equal(0, result.PurgedCount);
        Assert.Contains(expected, Assert.Single(result.Errors));
    }

    [Fact]
    public async Task TransportFailure_IsAnError_AndNeverLeaksTheToken()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException("connection refused"));
        using var client = Client(handler);

        var urls = await client.PurgeUrlsAsync(["https://cdn.example.com/a"], Ct);
        var prefix = await client.PurgeByPrefixAsync("cdn.example.com/prod", Ct);
        var everything = await client.PurgeEverythingAsync(Ct);

        foreach (var result in new[] { urls, prefix, everything })
        {
            Assert.False(result.Success);
            Assert.Equal("connection refused", Assert.Single(result.Errors));
        }
        Assert.False(await client.VerifyTokenAsync(Ct));
    }

    [Fact]
    public async Task ErrorMessages_NeverContainTheToken()
    {
        HttpResponseMessage[] responses =
        [
            Failure(10000, "Authentication error"),
            new(HttpStatusCode.BadGateway) { Content = new StringContent("<html/>") },
            Json(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":9109,"message":"Invalid access token"}]}"""),
        ];
        var handler = new FakeHandler(i => responses[i % responses.Length]);
        using var client = Client(handler);

        var all = new List<string>();
        for (var i = 0; i < responses.Length; i++)
            all.AddRange((await client.PurgeUrlsAsync(["https://cdn.example.com/a"], Ct)).Errors);

        Assert.Equal(3, all.Count);
        Assert.All(all, e => Assert.DoesNotContain(Token, e));
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var handler = new FakeHandler(_ => Ok());
        using var client = Client(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PurgeUrlsAsync(["https://cdn.example.com/a"], cts.Token));
    }

    [Fact]
    public async Task PurgeByPrefix_PostsPrefixes_AndMapsEnterpriseOnlyError()
    {
        var handler = new FakeHandler(i => i == 0 ? Ok() : Failure(1019, "Feature not available"));
        using var client = Client(handler);

        var ok = await client.PurgeByPrefixAsync("cdn.example.com/prod", Ct);
        var denied = await client.PurgeByPrefixAsync("cdn.example.com/prod", Ct);

        Assert.True(ok.Success);
        Assert.Equal("""{"prefixes":["cdn.example.com/prod"]}""", handler.Requests[0].Body);
        Assert.False(denied.Success);
        Assert.Contains("Enterprise", Assert.Single(denied.Errors));
    }

    [Fact]
    public async Task PurgeEverything_PostsPurgeEverythingTrue()
    {
        var handler = new FakeHandler(i => i == 0 ? Ok() : Failure(1234, "nope"));
        using var client = Client(handler);

        var ok = await client.PurgeEverythingAsync(Ct);
        var failed = await client.PurgeEverythingAsync(Ct);

        Assert.True(ok.Success);
        Assert.Equal("""{"purge_everything":true}""", handler.Requests[0].Body);
        Assert.False(failed.Success);
        Assert.Equal(["nope"], failed.Errors);
    }

    [Fact]
    public async Task VerifyToken_GetsZone_ReturnsStatus()
    {
        var handler = new FakeHandler(i => i == 0 ? Ok() : new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var client = Client(handler);

        Assert.True(await client.VerifyTokenAsync(Ct));
        Assert.False(await client.VerifyTokenAsync(Ct));
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal($"https://api.cloudflare.com/client/v4/zones/{Zone}", handler.Requests[0].Uri.ToString());
        Assert.Equal($"Bearer {Token}", handler.Requests[0].Auth);
    }

    [Fact]
    public void Constructor_RequiresZoneAndToken()
    {
        Assert.Throws<ArgumentNullException>(() => new CloudflarePurgeClient("", Token));
        Assert.Throws<ArgumentNullException>(() => new CloudflarePurgeClient(Zone, ""));
    }
}
