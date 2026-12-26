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
