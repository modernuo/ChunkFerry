using System.Net;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Storage;

namespace ChunkFerry.CLI.Tests;

public class S3ClientCacheControlTests : IDisposable
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? CacheControl)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.CacheControl?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chunkferry_s3cc_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static S3Client NewClient(HttpMessageHandler handler) => new(new S3Config
    {
        Endpoint = "https://s3.example.test",
        AccessKey = "ak",
        SecretKey = "sk",
        Bucket = "b",
        Region = "auto"
    }, handler);

    [Fact]
    public async Task ChannelJson_IsSentWithNoCache()
    {
        var handler = new CapturingHandler();
        using var client = NewClient(handler);

        await ReleaseUploadPlan.PublishChannelJsonAsync(new ReleaseUploadPlan.S3Target(client), "prod/channel.json", "{}",
            TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        Assert.Equal("no-cache", req.CacheControl);
    }

    private sealed class MultipartHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Method != HttpMethod.Post ? ""
                : request.RequestUri!.Query.Contains("uploadId=") ? "<Error><Code>InternalError</Code></Error>"
                : "<InitiateMultipartUploadResult><UploadId>u1</UploadId></InitiateMultipartUploadResult>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Multipart_ErrorInsideA200Response_Fails()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "0000.cfb");
        File.WriteAllBytes(file, new byte[S3Client.MultipartThreshold + 1]);
        using var client = NewClient(new MultipartHandler());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new ReleaseUploadPlan.S3Target(client).UploadAsync(
            new UploadItem(file, "prod/versions/1/bundles/0000.cfb", "application/octet-stream", ReleaseUploadPlan.ImmutableCacheControl),
            null, TestContext.Current.CancellationToken));
        Assert.Contains("InternalError", ex.ToString());
    }

    /// <summary>Cancels while the first part is uploading; like HttpClient, it sends nothing with a cancelled token.</summary>
    private sealed class CancelledPartHandler(CancellationTokenSource cts) : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Sent.Add($"{request.Method} {request.RequestUri!.Query}");
            if (request.Method == HttpMethod.Put)
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<InitiateMultipartUploadResult><UploadId>u1</UploadId></InitiateMultipartUploadResult>"),
            });
        }
    }

    [Fact]
    public async Task Multipart_Cancelled_StillRemovesTheUploadedParts()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "0000.cfb");
        File.WriteAllBytes(file, new byte[S3Client.MultipartThreshold + 1]);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler = new CancelledPartHandler(cts);
        using var client = NewClient(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.UploadFileAsync(file, "prod/versions/1/bundles/0000.cfb", cancellationToken: cts.Token));

        Assert.Equal("DELETE ?uploadId=u1", handler.Sent[^1]);
    }

    private sealed class CopyHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static Task CopyAsync(HttpMessageHandler handler) => new ReleaseUploadPlan.S3Target(NewClient(handler)).CopyAsync(
        "prod/versions/1.0+a/bundles/0000.cfb",
        new UploadItem("unused", "prod/versions/2/bundles/0000.cfb", "application/octet-stream", ReleaseUploadPlan.ImmutableCacheControl),
        TestContext.Current.CancellationToken);

    [Fact]
    public async Task Copy_NamesTheSource_ReplacesTheHeaders_AndSignsThem()
    {
        var handler = new CopyHandler(HttpStatusCode.OK,
            "\n <?xml version=\"1.0\"?>\n<CopyObjectResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><ETag>x</ETag></CopyObjectResult>");

        await CopyAsync(handler);

        var request = handler.Request!;
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.EndsWith("/prod/versions/2/bundles/0000.cfb", request.RequestUri!.AbsolutePath);
        Assert.Equal("b/prod/versions/1.0%2Ba/bundles/0000.cfb", request.Headers.GetValues("x-amz-copy-source").Single());
        Assert.Equal("REPLACE", request.Headers.GetValues("x-amz-metadata-directive").Single());
        Assert.Equal("public, max-age=31536000, immutable", request.Headers.CacheControl?.ToString());
        Assert.Equal("application/octet-stream", request.Content!.Headers.ContentType?.ToString());
        Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-copy-source;x-amz-date;x-amz-metadata-directive,",
            request.Headers.GetValues("Authorization").Single());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "<Error><Code>InternalError</Code></Error>")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.NotImplemented, "<Error><Code>NotImplemented</Code></Error>")]
    public async Task Copy_NotDone_Fails_AlsoWithA200(HttpStatusCode status, string body) =>
        await Assert.ThrowsAsync<HttpRequestException>(() => CopyAsync(new CopyHandler(status, body)));

    [Fact]
    public async Task SmallBundle_SinglePut_IsSentImmutable()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "0000.cfb");
        File.WriteAllBytes(file, [1, 2, 3]);
        var handler = new CapturingHandler();
        using var client = NewClient(handler);

        await new ReleaseUploadPlan.S3Target(client).UploadAsync(
            new UploadItem(file, "prod/versions/1/bundles/0000.cfb", "application/octet-stream", ReleaseUploadPlan.ImmutableCacheControl),
            null, TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal("public, max-age=31536000, immutable", req.CacheControl);
    }
}
