using System.Net;
using System.Text;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Storage;
using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>Temporary AWS credentials: the session token goes with every request and never into a message.</summary>
public sealed class S3SessionTokenTests
{
    private const string Token = "session/token+value==";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static S3Config Config(string? token = Token, string endpoint = "https://s3.example.test") => ProfileCredentials.Create(
        new PublishProfile { Endpoint = endpoint, Bucket = "b", PathStyle = true },
        new S3Credentials { AccessKey = "ASIAEXAMPLE", SecretKey = "sk", SessionToken = token });

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body) };

    [Fact]
    public async Task EveryRequest_SendsAndSignsTheToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new Handler(_ => Answer(HttpStatusCode.OK, "<Result/>"));
        using var client = new S3Client(Config(), handler);

        await client.UploadStreamAsync(new MemoryStream([1]), "a", cancellationToken: ct);
        await client.GetObjectBytesAsync("a", 100, ct);
        await client.GetObjectInfoAsync("a", ct);
        await client.ListObjectsAsync("a", ct);
        await client.ListPrefixesAsync("a", ct);
        await client.DeleteObjectAsync("a", ct);
        await client.DeleteObjectsAsync(["a"], ct);
        await client.TestConnectivityAsync(ct);
        await client.ListBucketsAsync(ct);
        await client.CreateBucketAsync("c", ct);

        Assert.Equal(10, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(Token, r.Headers.GetValues("x-amz-security-token").Single());
            Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-date;x-amz-security-token,", r.Headers.GetValues("Authorization").Single());
        });
    }

    [Fact]
    public async Task ExpiredToken_SaysSo_AndDoesNotRepeatTheToken()
    {
        var body = $"<Error><Code>ExpiredToken</Code><Message>The provided token has expired.</Message><Token-0>{Token}</Token-0></Error>";
        using var client = new S3Client(Config(), new Handler(_ => Answer(HttpStatusCode.BadRequest, body)));
        var ct = TestContext.Current.CancellationToken;

        var put = await Assert.ThrowsAsync<HttpRequestException>(() => client.UploadStreamAsync(new MemoryStream([1]), "a", cancellationToken: ct));
        var get = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetObjectBytesAsync("a", 100, ct));

        Assert.All([put, get], ex =>
        {
            Assert.Contains("ExpiredToken", ex.Message);
            Assert.Contains("CHUNKFERRY_S3_SESSION_TOKEN", ex.Message);
            Assert.DoesNotContain(Token, ex.ToString());
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Head_HasNoErrorBody_SoItNamesTheTokenAsAPossibleCause(HttpStatusCode status)
    {
        using var client = new S3Client(Config(), new Handler(_ => Answer(status)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetObjectInfoAsync("a", TestContext.Current.CancellationToken));

        Assert.Contains("may have expired", ex.Message);
    }

    /// <summary>SignatureDoesNotMatch echoes the signed headers, as text and as hex bytes.</summary>
    [Fact]
    public async Task SignatureError_DoesNotRepeatTheToken()
    {
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(Token));
        var body = "<Error><Code>SignatureDoesNotMatch</Code><Message>Check your key.</Message>" +
            $"<CanonicalRequest>x-amz-security-token:{Token}</CanonicalRequest><CanonicalRequestBytes>{hex}</CanonicalRequestBytes></Error>";
        using var client = new S3Client(Config(), new Handler(_ => Answer(HttpStatusCode.Forbidden, body)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.DeleteObjectAsync("a", TestContext.Current.CancellationToken));

        Assert.Contains("SignatureDoesNotMatch: Check your key.", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(hex, ex.Message);
    }

    /// <summary>HttpClient drops Authorization when it follows a redirect, but would send the token on to the other host.</summary>
    [Fact]
    public async Task Redirect_IsNotFollowed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var requests = 0;
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(ct);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                var reply = ++requests == 1 ? $"307 Temporary Redirect\r\nLocation: {origin}/elsewhere" : "200 OK";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct);
            }
        }, ct);
        using var client = new S3Client(Config(endpoint: origin));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetObjectBytesAsync("a", 100, ct));

        Assert.Equal(1, requests);
        listener.Stop();
        await Assert.ThrowsAnyAsync<Exception>(() => server);
    }
}
