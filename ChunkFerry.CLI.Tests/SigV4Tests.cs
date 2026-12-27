using System.Net;
using System.Security.Cryptography;
using System.Text;
using ChunkFerry.CLI.Storage;

namespace ChunkFerry.CLI.Tests;

/// <summary>Known answers from the AWS SigV4 test suite and the S3 SigV4 documentation examples.</summary>
public class SigV4Tests
{
    private const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // aws-sig-v4-test-suite credentials and clock.
    private static readonly DateTime SuiteTime = new(2015, 8, 30, 12, 36, 0, DateTimeKind.Utc);
    private const string SuiteKey = "AKIDEXAMPLE";
    private const string SuiteSecret = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";

    private static SigV4.Signature Suite(string method, string pathAndQuery, string payloadHash = EmptyHash,
        params (string Name, string Value)[] extra)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Host", "example.amazonaws.com"),
            new("X-Amz-Date", "20150830T123600Z"),
        };
        headers.AddRange(extra.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)));
        return SigV4.Sign(method, new Uri("https://example.amazonaws.com" + pathAndQuery), headers, payloadHash, SuiteTime,
            "us-east-1", "service", SuiteKey, SuiteSecret);
    }

    [Fact]
    public void GetVanilla()
    {
        var s = Suite("GET", "/");
        Assert.Equal(
            "GET\n/\n\nhost:example.amazonaws.com\nx-amz-date:20150830T123600Z\n\nhost;x-amz-date\n" + EmptyHash,
            s.CanonicalRequest);
        Assert.Equal(
            "AWS4-HMAC-SHA256\n20150830T123600Z\n20150830/us-east-1/service/aws4_request\n" +
            "bb579772317eb040ac9ed261061d46c1f17a8133879d6129b6e1c25292927e63",
            s.StringToSign);
        Assert.Equal("5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31", s.Value);
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request, " +
            "SignedHeaders=host;x-amz-date, Signature=5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31",
            s.Authorization);
    }

    [Theory]
    [InlineData("/?Param2=value2&Param1=value1", "Param1=value1&Param2=value2",
        "b97d918cfa904a5beff61c982a1b6f458b799221646efd99d3219ec94cdf2500")] // get-vanilla-query-order-key-case
    [InlineData("/?Param1=value1", "Param1=value1",
        "a67d582fa61cc504c4bae71f336f98b97f1ea3c7a6bfe1b6e45aec72011b9aeb")] // get-vanilla-empty-query-key
    [InlineData("/?-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz=-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
        "-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz=-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
        "9c3e54bfcdf0b19771a7f523ee5669cdf59bc7cc0884027167c21bb143a40197")] // get-vanilla-query-unreserved
    [InlineData("/?\u1234=bar", "%E1%88%B4=bar",
        "2cdec8eed098649ff3a119c94853b13c643bcf08f8b0a1d91e12c9027818dd04")] // get-vanilla-utf8-query
    public void GetVanillaQuery(string pathAndQuery, string canonicalQuery, string signature)
    {
        var s = Suite("GET", pathAndQuery);
        Assert.Equal(canonicalQuery, s.CanonicalRequest.Split('\n')[2]);
        Assert.Equal(signature, s.Value);
    }

    [Theory]
    [InlineData("/example space/", "/example%20space/", "652487583200325589f1fba4c7e578f72c47cb61beeca81406b39ddec1366741")] // get-space
    [InlineData("/\u1234", "/%E1%88%B4", "8318018e0b0f223aa2bbf98705b62bb787dc9c0e678f255a891fd03141be5d85")] // get-utf8
    [InlineData("/-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
        "/-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
        "07ef7494c76fa4850883e2b006601f940f8a34d404d0cfa977f52a65bbf5f24f")] // get-unreserved
    public void CanonicalUri(string path, string canonicalUri, string signature)
    {
        var s = Suite("GET", path);
        Assert.Equal(canonicalUri, s.CanonicalRequest.Split('\n')[1]);
        Assert.Equal(signature, s.Value);
    }

    [Fact]
    public void PostVanilla() =>
        Assert.Equal("5da7c1a2acd57cee7505fc6676e4e544621c30862966e37dddb68e92efbe5d6b", Suite("POST", "/").Value);

    [Theory]
    [InlineData("application/x-www-form-urlencoded", "ff11897932ad3f4e8b18135d722051e5ac45fc38421b1da7b9d196a0fe09473a")]
    [InlineData("application/x-www-form-urlencoded; charset=utf8", "1a72ec8f64bd914b0e42e42607c7fbce7fb2c7465f63e3092b3b0d39fa77a6fe")]
    public void PostXWwwFormUrlencoded(string contentType, string signature)
    {
        var payload = Convert.ToHexStringLower(SHA256.HashData("Param1=value1"u8));
        var s = Suite("POST", "/", payload, ("Content-Type", contentType));
        Assert.Equal("content-type;host;x-amz-date", s.SignedHeaders);
        Assert.Equal(signature, s.Value);
    }

    [Fact]
    public void GetHeaderValueTrim()
    {
        var s = Suite("GET", "/", EmptyHash, ("My-Header1", " value1"), ("My-Header2", " \"a   b   c\""));
        Assert.Contains("my-header1:value1\nmy-header2:\"a b c\"\n", s.CanonicalRequest);
        Assert.Equal("acc3ed3afb60bb290fc8d2dd0098b9911fcaa05412b367055dee359757a9c736", s.Value);
    }

    [Fact]
    public void GetHeaderKeyDuplicate()
    {
        var s = Suite("GET", "/", EmptyHash, ("My-Header1", "value2"), ("My-Header1", "value2"), ("My-Header1", "value1"));
        Assert.Contains("my-header1:value2,value2,value1\n", s.CanonicalRequest);
        Assert.Equal("c9d5ea9f3f72853aea855b47ea873832890dbdd183b4468f858259531a5138ea", s.Value);
    }

    [Fact]
    public void PostStsHeaderBefore_SignsTheSessionToken()
    {
        var s = Suite("POST", "/", EmptyHash, ("X-Amz-Security-Token",
            "AQoDYXdzEPT//////////wEXAMPLEtc764bNrC9SAPBSM22wDOk4x4HIZ8j4FZTwdQWLWsKWHGBuFqwAeMicRXmxfpSPfIeoIYRqTflfKD8YUu" +
            "wthAx7mSEI/qkPpKPi/kMcGdQrmGdeehM4IC1NtBmUpp2wUE8phUZampKsburEDy0KPkyQDYwT7WZ0wq5VSXDvp75YU9HFvlRd8Tx6q6fE8YQc" +
            "HNVXAkiY9q6d+xo0rKwT38xVqr7ZD0u0iPPkUL64lIZbqBAz+scqKmlzm8FDrypNC9Yjc8fPOLn9FX9KSYvKTr4rvx3iSIlTJabIQwj2ICCR/o" +
            "LxBA=="));
        Assert.Equal("host;x-amz-date;x-amz-security-token", s.SignedHeaders);
        Assert.Equal("85d96828115b5dc0cfc3bd16ad9e210dd772bbebba041836c64533a82be05ead", s.Value);
    }

    // S3 documentation examples (examplebucket, 2013-05-24).
    private static readonly DateTime S3Time = new(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc);

    private static SigV4.Signature S3(string method, string pathAndQuery, string payloadHash, params (string Name, string Value)[] extra)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Host", "examplebucket.s3.amazonaws.com"),
            new("x-amz-date", "20130524T000000Z"),
            new("x-amz-content-sha256", payloadHash),
        };
        headers.AddRange(extra.Select(h => new KeyValuePair<string, string>(h.Name, h.Value)));
        return SigV4.Sign(method, new Uri("https://examplebucket.s3.amazonaws.com" + pathAndQuery), headers, payloadHash,
            S3Time, "us-east-1", "s3", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");
    }

    [Fact]
    public void S3_GetObject_WithRange()
    {
        var s = S3("GET", "/test.txt", EmptyHash, ("Range", "bytes=0-9"));
        Assert.Equal(
            "GET\n/test.txt\n\nhost:examplebucket.s3.amazonaws.com\nrange:bytes=0-9\n" +
            $"x-amz-content-sha256:{EmptyHash}\nx-amz-date:20130524T000000Z\n\n" +
            $"host;range;x-amz-content-sha256;x-amz-date\n{EmptyHash}",
            s.CanonicalRequest);
        Assert.Equal(
            "AWS4-HMAC-SHA256\n20130524T000000Z\n20130524/us-east-1/s3/aws4_request\n" +
            "7344ae5b7ee6c3e7e6b0fe0640412a37625d1fbfff95c48bbb2dc43964946972",
            s.StringToSign);
        Assert.Equal("f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41", s.Value);
    }

    [Fact]
    public void S3_PutObject_KeyNeedingEncoding_WithPayloadHash()
    {
        var payload = Convert.ToHexStringLower(SHA256.HashData("Welcome to Amazon S3."u8));
        Assert.Equal("44ce7dd67c959e0d3524ffac1771dfbba87d2b6b4b4e99e42034a8b803f8b072", payload);
        var s = S3("PUT", "/test$file.text", payload,
            ("Date", "Fri, 24 May 2013 00:00:00 GMT"), ("x-amz-storage-class", "REDUCED_REDUNDANCY"));
        Assert.Equal("/test%24file.text", s.CanonicalRequest.Split('\n')[1]);
        Assert.Equal("date;host;x-amz-content-sha256;x-amz-date;x-amz-storage-class", s.SignedHeaders);
        Assert.Equal("98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd", s.Value);
    }

    [Fact]
    public void S3_GetBucketLifecycle_BareQueryNameGetsEmptyValue()
    {
        var s = S3("GET", "/?lifecycle", EmptyHash);
        Assert.Equal("lifecycle=", s.CanonicalRequest.Split('\n')[2]);
        Assert.Equal("fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543", s.Value);
    }

    [Fact]
    public void S3_ListObjects()
    {
        var s = S3("GET", "/?max-keys=2&prefix=J", EmptyHash);
        Assert.Equal("max-keys=2&prefix=J", s.CanonicalRequest.Split('\n')[2]);
        Assert.Equal("34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7", s.Value);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var body = request.RequestUri!.Query.Contains("uploads")
                ? "<InitiateMultipartUploadResult><UploadId>u1</UploadId></InitiateMultipartUploadResult>"
                : request.RequestUri.Query.Contains("list-type")
                    ? "<ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>"
                    : "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static S3Client Client(CapturingHandler handler, string? sessionToken = null) => new(new S3Config
    {
        Endpoint = "https://s3.example.test",
        AccessKey = "AKIAIOSFODNN7EXAMPLE",
        SecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
        SessionToken = sessionToken,
        Bucket = "bucket",
        Region = "auto",
    }, handler)
    {
        UtcNow = () => S3Time,
    };

    /// <summary>The expected signature for a hand-written canonical request, computed without <see cref="SigV4"/>.</summary>
    private static string ExpectedSignature(string canonicalRequest)
    {
        static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"), "20130524");
        key = Hmac(Hmac(Hmac(key, "auto"), "s3"), "aws4_request");
        var stringToSign = "AWS4-HMAC-SHA256\n20130524T000000Z\n20130524/auto/s3/aws4_request\n" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
        return Convert.ToHexStringLower(Hmac(key, stringToSign));
    }

    private static string SignedHeaders(string? token) =>
        "host;x-amz-content-sha256;x-amz-date" + (token is null ? "" : ";x-amz-security-token");

    private static string Canonical(string method, string uri, string query, string? token = null) =>
        $"{method}\n{uri}\n{query}\nhost:s3.example.test\nx-amz-content-sha256:UNSIGNED-PAYLOAD\nx-amz-date:20130524T000000Z\n" +
        (token is null ? "" : $"x-amz-security-token:{token}\n") + $"\n{SignedHeaders(token)}\nUNSIGNED-PAYLOAD";

    private static void AssertSigned(HttpRequestMessage request, string canonical, string? token = null)
    {
        Assert.Equal("UNSIGNED-PAYLOAD", request.Headers.GetValues("x-amz-content-sha256").Single());
        Assert.Equal("20130524T000000Z", request.Headers.GetValues("x-amz-date").Single());
        Assert.Equal(token, request.Headers.TryGetValues("x-amz-security-token", out var sent) ? sent.Single() : null);
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/auto/s3/aws4_request, " +
            $"SignedHeaders={SignedHeaders(token)}, Signature={ExpectedSignature(canonical)}",
            request.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task S3Client_PutKeyWithSpacesAndReservedCharacters_EncodesPathOnce()
    {
        var handler = new CapturingHandler();
        using var client = Client(handler);

        await client.UploadStreamAsync(new MemoryStream([1, 2, 3]), "versions/1.0 beta+1/a$b (1).bin",
            cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        AssertSigned(request, Canonical("PUT", "/bucket/versions/1.0%20beta%2B1/a%24b%20%281%29.bin", ""));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("session/token+value==")]
    public async Task S3Client_Multipart_SignsEveryRequest(string? token)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cf-sigv4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "big.cfb");
            await using (var fs = File.Create(file)) fs.SetLength(S3Client.MultipartThreshold + 1);
            var handler = new CapturingHandler();
            using var client = Client(handler, token);

            await client.UploadFileAsync(file, "bundles/0000.cfb", cancellationToken: TestContext.Current.CancellationToken);

            AssertSigned(handler.Requests[0], Canonical("POST", "/bucket/bundles/0000.cfb", "uploads=", token), token);
            AssertSigned(handler.Requests[1], Canonical("PUT", "/bucket/bundles/0000.cfb", "partNumber=1&uploadId=u1", token), token);
            AssertSigned(handler.Requests[2], Canonical("POST", "/bucket/bundles/0000.cfb", "uploadId=u1", token), token);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task S3Client_ListPrefixes_SortsAndEncodesQuery()
    {
        var handler = new CapturingHandler();
        using var client = Client(handler);

        await client.ListPrefixesAsync("versions/", TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        AssertSigned(request, Canonical("GET", "/bucket/", "delimiter=%2F&list-type=2&prefix=versions%2F"));
    }
}
