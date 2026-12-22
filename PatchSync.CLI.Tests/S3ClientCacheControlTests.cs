using System.Net;
using PatchSync.CLI.Config;
using PatchSync.CLI.Publishing;
using PatchSync.CLI.Storage;

namespace PatchSync.CLI.Tests;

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

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "patchsync_s3cc_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static S3Client NewClient(CapturingHandler handler) => new(new S3Config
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

    [Fact]
    public async Task SmallBundle_SinglePut_IsSentImmutable()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "0000.psb");
        File.WriteAllBytes(file, [1, 2, 3]);
        var handler = new CapturingHandler();
        using var client = NewClient(handler);

        await new ReleaseUploadPlan.S3Target(client).UploadAsync(
            new UploadItem(file, "prod/versions/1/bundles/0000.psb", "application/octet-stream", ReleaseUploadPlan.ImmutableCacheControl),
            null, TestContext.Current.CancellationToken);

        var req = Assert.Single(handler.Requests);
        Assert.Equal("public, max-age=31536000, immutable", req.CacheControl);
    }
}
