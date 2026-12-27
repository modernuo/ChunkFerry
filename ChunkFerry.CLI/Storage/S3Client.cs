using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.Storage;

/// <summary>Minimal S3-compatible client with SigV4 signing; no AWS SDK, so it stays NativeAOT-safe.</summary>
public sealed class S3Client : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly S3Config _config;
    private readonly string _service = "s3";

    public const long MultipartThreshold = 5 * 1024 * 1024;

    public const long MultipartPartSize = 50 * 1024 * 1024;

    public S3Client(S3Config config) : this(config, null) { }

    /// <summary>Test seam: sends through <paramref name="handler"/> instead of the network.</summary>
    public S3Client(S3Config config, HttpMessageHandler? handler)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));

        if (string.IsNullOrEmpty(_config.Endpoint))
            throw new ArgumentException("S3 endpoint is required", nameof(config));
        if (string.IsNullOrEmpty(_config.AccessKey))
            throw new ArgumentException("S3 access key is required", nameof(config));
        if (string.IsNullOrEmpty(_config.SecretKey))
            throw new ArgumentException("S3 secret key is required", nameof(config));
        if (string.IsNullOrEmpty(_config.Bucket))
            throw new ArgumentException("S3 bucket is required", nameof(config));

        // Following a redirect would drop Authorization but send the session token to the other host.
        _httpClient = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
    }

    /// <summary>Uses multipart upload for large files.</summary>
    public async Task UploadFileAsync(
        string localPath,
        string remotePath,
        string? contentType = null,
        IProgress<UploadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? cacheControl = null)
    {
        var fileInfo = new FileInfo(localPath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException("File not found", localPath);

        remotePath = NormalizePath(remotePath);
        contentType ??= GetContentType(remotePath);

        if (fileInfo.Length > MultipartThreshold)
        {
            await UploadMultipartAsync(localPath, remotePath, contentType, progress, cancellationToken, cacheControl);
        }
        else
        {
            await UploadSingleAsync(localPath, remotePath, contentType, progress, cancellationToken, cacheControl);
        }
    }

    public async Task UploadStreamAsync(
        Stream stream,
        string remotePath,
        string? contentType = null,
        CancellationToken cancellationToken = default,
        string? cacheControl = null)
    {
        remotePath = NormalizePath(remotePath);
        contentType ??= GetContentType(remotePath);

        var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        await SendRequestAsync(HttpMethod.Put, remotePath, content, cancellationToken, cacheControl);
    }

    /// <summary>Copies an object within the bucket (CopyObject), with new headers.</summary>
    /// <exception cref="HttpRequestException">The storage did not copy it.</exception>
    public async Task CopyObjectAsync(string fromPath, string toPath, string contentType, string cacheControl,
        CancellationToken cancellationToken = default)
    {
        toPath = NormalizePath(toPath);
        var source = $"{_config.Bucket}/{NormalizePath(fromPath)}";
        var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        var request = CreateSignedRequest(HttpMethod.Put, BuildUri(toPath), content,
            new("x-amz-copy-source", string.Join('/', source.Split('/').Select(Uri.EscapeDataString))),
            new("x-amz-metadata-directive", "REPLACE"));
        request.Headers.CacheControl = CacheControlHeaderValue.Parse(cacheControl);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response);
        // S3 can answer 200 and then report a failure in the body.
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (RootName(body) != "CopyObjectResult")
            throw new HttpRequestException($"S3 could not copy to {toPath}: {Describe(response.StatusCode, body)}");
    }

    private static string? RootName(string xml)
    {
        try { return XDocument.Parse(xml.Trim()).Root?.Name.LocalName; }
        catch (System.Xml.XmlException) { return null; }
    }

    private async Task UploadSingleAsync(
        string localPath,
        string remotePath,
        string contentType,
        IProgress<UploadProgress>? progress,
        CancellationToken cancellationToken,
        string? cacheControl)
    {
        await using var stream = new FileStream(
            localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var fileSize = stream.Length;
        var progressStream = new ProgressStream(stream, fileSize, progress);

        var content = new StreamContent(progressStream);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Headers.ContentLength = fileSize;

        await SendRequestAsync(HttpMethod.Put, remotePath, content, cancellationToken, cacheControl);
    }

    private async Task UploadMultipartAsync(
        string localPath,
        string remotePath,
        string contentType,
        IProgress<UploadProgress>? progress,
        CancellationToken cancellationToken,
        string? cacheControl)
    {
        var fileInfo = new FileInfo(localPath);
        var totalSize = fileInfo.Length;
        var uploadedBytes = 0L;

        var uploadId = await InitiateMultipartUploadAsync(remotePath, contentType, cancellationToken, cacheControl);

        try
        {
            var parts = new List<(int PartNumber, string ETag)>();
            var partNumber = 1;

            await using var stream = new FileStream(
                localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer = new byte[MultipartPartSize];

            while (true)
            {
                var bytesRead = await ReadFullBufferAsync(stream, buffer, cancellationToken);
                if (bytesRead == 0)
                    break;

                var partData = bytesRead < buffer.Length
                    ? buffer[..bytesRead]
                    : buffer;

                var etag = await UploadPartAsync(
                    remotePath, uploadId, partNumber, partData, cancellationToken);

                parts.Add((partNumber, etag));
                partNumber++;

                uploadedBytes += bytesRead;
                progress?.Report(new UploadProgress(uploadedBytes, totalSize, remotePath));
            }

            await CompleteMultipartUploadAsync(remotePath, uploadId, parts, cancellationToken);
        }
        catch
        {
            try
            {
                // Not the caller's token: after Ctrl+C it is cancelled, and the parts would stay in the bucket.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await AbortMultipartUploadAsync(remotePath, uploadId, cleanup.Token);
            }
            catch
            {
                // Best effort; the upload failure is rethrown.
            }
            throw;
        }
    }

    private async Task<int> ReadFullBufferAsync(
        Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead),
                cancellationToken);

            if (bytesRead == 0)
                break;

            totalRead += bytesRead;
        }
        return totalRead;
    }

    private async Task<string> InitiateMultipartUploadAsync(
        string path, string contentType, CancellationToken cancellationToken, string? cacheControl = null)
    {
        var uri = BuildUri(path + "?uploads");
        var request = CreateSignedRequest(HttpMethod.Post, uri, null);
        if (cacheControl is not null)
            request.Headers.CacheControl = CacheControlHeaderValue.Parse(cacheControl);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response);

        var xml = await response.Content.ReadAsStringAsync(cancellationToken);
        var doc = XDocument.Parse(xml);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

        return doc.Descendants(ns + "UploadId").First().Value;
    }

    private async Task<string> UploadPartAsync(
        string path, string uploadId, int partNumber, byte[] data, CancellationToken cancellationToken)
    {
        var uri = BuildUri($"{path}?partNumber={partNumber}&uploadId={uploadId}");
        var content = new ByteArrayContent(data);
        var request = CreateSignedRequest(HttpMethod.Put, uri, content);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response);

        return response.Headers.ETag?.Tag.Trim('"') ?? "";
    }

    private async Task CompleteMultipartUploadAsync(
        string path, string uploadId, List<(int PartNumber, string ETag)> parts,
        CancellationToken cancellationToken)
    {
        var uri = BuildUri($"{path}?uploadId={uploadId}");

        var xml = new XElement("CompleteMultipartUpload",
            parts.Select(p => new XElement("Part",
                new XElement("PartNumber", p.PartNumber),
                new XElement("ETag", p.ETag))));

        var content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml");
        var request = CreateSignedRequest(HttpMethod.Post, uri, content);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response);
        // S3 can answer 200 and then report a failure in the body.
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (body.Contains("<Error>", StringComparison.Ordinal))
            throw new HttpRequestException($"S3 could not complete the upload of {path}: {Describe(response.StatusCode, body)}");
    }

    private async Task AbortMultipartUploadAsync(
        string path, string uploadId, CancellationToken cancellationToken)
    {
        var uri = BuildUri($"{path}?uploadId={uploadId}");
        var request = CreateSignedRequest(HttpMethod.Delete, uri, null);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        // Abort is cleanup: never throw.
    }

    private async Task SendRequestAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken, string? cacheControl = null)
    {
        var uri = BuildUri(path);
        var request = CreateSignedRequest(method, uri, content);
        // Cache-Control is a general header: it belongs on the request, not on content.Headers (which drops it).
        // It is not part of SignedHeaders, so signing is unaffected.
        if (cacheControl is not null)
            request.Headers.CacheControl = CacheControlHeaderValue.Parse(cacheControl);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response);
    }

    private Uri BuildUri(string path)
    {
        var endpoint = _config.Endpoint!.TrimEnd('/');

        if (_config.PathStyle)
        {
            return new Uri($"{endpoint}/{_config.Bucket}/{path.TrimStart('/')}");
        }
        else
        {
            var uri = new Uri(endpoint);
            return new Uri($"{uri.Scheme}://{_config.Bucket}.{uri.Host}/{path.TrimStart('/')}");
        }
    }

    /// <summary>Clock used for request signing; tests pin it.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private HttpRequestMessage CreateSignedRequest(
        HttpMethod method, Uri uri, HttpContent? content, params KeyValuePair<string, string>[] amzHeaders)
    {
        var request = new HttpRequestMessage(method, uri);
        if (content != null)
            request.Content = content;

        var now = UtcNow();
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        request.Headers.Add("x-amz-date", amzDate);
        request.Headers.Add("x-amz-content-sha256", SigV4.UnsignedPayload);
        request.Headers.Host = uri.Host;

        List<KeyValuePair<string, string>> signed =
        [
            new("host", uri.Host),
            new("x-amz-content-sha256", SigV4.UnsignedPayload),
            new("x-amz-date", amzDate),
        ];
        if (!string.IsNullOrEmpty(_config.SessionToken))
        {
            request.Headers.Add("x-amz-security-token", _config.SessionToken);
            signed.Add(new("x-amz-security-token", _config.SessionToken));
        }

        foreach (var header in amzHeaders)
        {
            request.Headers.Add(header.Key, header.Value);
            signed.Add(header);
        }

        var signature = SigV4.Sign(
            method.Method, uri, signed,
            SigV4.UnsignedPayload, now, _config.Region ?? "us-east-1", _service, _config.AccessKey!, _config.SecretKey!);
        request.Headers.TryAddWithoutValidation("Authorization", signature.Authorization);
        return request;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException(
                $"S3 request failed: {response.StatusCode} - {Describe(response.StatusCode, body)}");
        }
    }

    /// <summary>
    /// The error body for a message. S3 repeats the session token in some of them (as text and as hex bytes), so with a
    /// token only the code and message are shown.
    /// </summary>
    private string Describe(HttpStatusCode status, string body)
    {
        if (string.IsNullOrEmpty(_config.SessionToken)) return body;

        const string renew = $"Get new temporary credentials, set {EnvCredentialStore.AccessKey}, {EnvCredentialStore.SecretKey} and " +
                             $"{EnvCredentialStore.SessionToken} again, and run the same command.";
        XElement? error = null;
        try { error = XDocument.Parse(body).Root; }
        catch (System.Xml.XmlException) { }
        var ns = error?.Name.Namespace ?? XNamespace.None;
        var code = error?.Element(ns + "Code")?.Value;
        if (code is null)
        {
            return status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden
                ? $"access was refused, and the session token may have expired. If it has: {renew}"
                : "no error code";
        }
        var text = $"{code}: {error!.Element(ns + "Message")?.Value}".Replace(_config.SessionToken, "***", StringComparison.Ordinal);
        return code == "ExpiredToken" ? $"{text} The session token has expired. {renew}" : text;
    }

    private string NormalizePath(string path)
    {
        path = path.Replace('\\', '/').TrimStart('/');
        if (!string.IsNullOrEmpty(_config.Prefix))
        {
            var prefix = _config.Prefix.Replace('\\', '/').Trim('/');
            path = $"{prefix}/{path}";
        }
        return path;
    }

    private static string GetContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".json" => "application/json",
            ".sig" => "application/octet-stream",
            ".vsig" => "application/octet-stream",
            ".exe" => "application/octet-stream",
            ".dll" => "application/octet-stream",
            ".zip" => "application/zip",
            ".zst" => "application/zstd",
            ".gz" => "application/gzip",
            ".txt" => "text/plain",
            ".html" => "text/html",
            ".css" => "text/css",
            ".js" => "application/javascript",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp3" => "audio/mpeg",
            ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            _ => "application/octet-stream"
        };
    }

    public async Task<bool> ObjectExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = await GetObjectInfoAsync(path, cancellationToken);
        return info != null;
    }

    /// <summary>Returns null if missing; throws when larger than <paramref name="maxBytes"/>.</summary>
    public async Task<byte[]?> GetObjectBytesAsync(string path, long maxBytes, CancellationToken cancellationToken = default)
    {
        path = NormalizePath(path);
        var request = CreateSignedRequest(HttpMethod.Get, BuildUri(path), null);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"S3 GET request failed: {response.StatusCode} - {Describe(response.StatusCode, body)}");
        }
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException($"Remote object '{path}' is larger than {maxBytes} bytes.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (ms.Length + n > maxBytes)
                throw new InvalidDataException($"Remote object '{path}' is larger than {maxBytes} bytes.");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>Returns null if the object does not exist.</summary>
    public async Task<S3ObjectInfo?> GetObjectInfoAsync(string path, CancellationToken cancellationToken = default)
    {
        path = NormalizePath(path);
        var uri = BuildUri(path);
        var request = CreateSignedRequest(HttpMethod.Head, uri, null);

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"S3 HEAD request failed: {response.StatusCode} - {Describe(response.StatusCode, body)}");
        }

        var etag = response.Headers.ETag?.Tag.Trim('"') ?? "";
        var size = response.Content.Headers.ContentLength ?? 0;
        var lastModified = response.Content.Headers.LastModified?.UtcDateTime ?? DateTime.UtcNow;

        return new S3ObjectInfo
        {
            Key = path,
            Size = size,
            ETag = etag,
            LastModified = lastModified
        };
    }

    public async Task<List<S3ObjectInfo>> ListObjectsAsync(
        string prefix,
        CancellationToken cancellationToken = default)
    {
        prefix = NormalizePath(prefix);
        var results = new List<S3ObjectInfo>();
        string? continuationToken = null;

        do
        {
            var query = $"list-type=2&prefix={Uri.EscapeDataString(prefix)}";
            if (continuationToken != null)
                query += $"&continuation-token={Uri.EscapeDataString(continuationToken)}";

            var uri = BuildUri($"?{query}");
            var request = CreateSignedRequest(HttpMethod.Get, uri, null);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response);

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            foreach (var content in doc.Descendants(ns + "Contents"))
            {
                var key = content.Element(ns + "Key")?.Value ?? "";
                var sizeStr = content.Element(ns + "Size")?.Value ?? "0";
                var etag = content.Element(ns + "ETag")?.Value.Trim('"') ?? "";
                var lastModStr = content.Element(ns + "LastModified")?.Value;

                results.Add(new S3ObjectInfo
                {
                    Key = key,
                    Size = long.Parse(sizeStr),
                    ETag = etag,
                    LastModified = lastModStr != null ? DateTime.Parse(lastModStr) : DateTime.UtcNow
                });
            }

            var isTruncated = doc.Descendants(ns + "IsTruncated").FirstOrDefault()?.Value == "true";
            continuationToken = isTruncated
                ? doc.Descendants(ns + "NextContinuationToken").FirstOrDefault()?.Value
                : null;

        } while (continuationToken != null);

        return results;
    }

    public async Task DeleteObjectsAsync(
        IEnumerable<string> keys,
        CancellationToken cancellationToken = default)
    {
        var keyList = keys.Select(k => NormalizePath(k)).ToList();
        if (keyList.Count == 0)
            return;

        // S3 allows up to 1000 keys per delete request.
        const int batchSize = 1000;

        foreach (var batch in keyList.Chunk(batchSize))
        {
            var deleteXml = new XElement("Delete",
                batch.Select(key => new XElement("Object",
                    new XElement("Key", key))));

            var content = new StringContent(deleteXml.ToString(), Encoding.UTF8, "application/xml");

            var uri = BuildUri("?delete");
            var request = CreateSignedRequest(HttpMethod.Post, uri, content);

            // DeleteObjects requires Content-MD5.
            var bodyBytes = Encoding.UTF8.GetBytes(deleteXml.ToString());
            var md5 = Convert.ToBase64String(MD5.HashData(bodyBytes));
            request.Content!.Headers.Add("Content-MD5", md5);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response);
        }
    }

    public async Task DeleteObjectAsync(string path, CancellationToken cancellationToken = default)
    {
        path = NormalizePath(path);
        var uri = BuildUri(path);
        var request = CreateSignedRequest(HttpMethod.Delete, uri, null);

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        // 404: already gone.
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(response);
    }

    /// <summary>Verifies credentials and bucket access with a one-key list.</summary>
    public async Task<bool> TestConnectivityAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var query = "list-type=2&max-keys=1";
            var uri = BuildUri($"?{query}");
            var request = CreateSignedRequest(HttpMethod.Get, uri, null);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>May return empty on providers with bucket-scoped tokens (e.g. R2).</summary>
    public async Task<List<string>> ListBucketsAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<string>();

        try
        {
            var endpoint = _config.Endpoint!.TrimEnd('/');
            var uri = new Uri($"{endpoint}/");
            var request = CreateSignedRequest(HttpMethod.Get, uri, null);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response);

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            foreach (var bucket in doc.Descendants(ns + "Bucket"))
            {
                var name = bucket.Element(ns + "Name")?.Value;
                if (!string.IsNullOrEmpty(name))
                    results.Add(name);
            }
        }
        catch (HttpRequestException)
        {
            // Bucket-scoped tokens may not allow ListBuckets.
        }

        return results;
    }

    /// <summary>Lists common prefixes ("folders") under a path.</summary>
    public async Task<List<string>> ListPrefixesAsync(
        string prefix,
        CancellationToken cancellationToken = default)
    {
        prefix = NormalizePath(prefix);
        if (!prefix.EndsWith('/') && !string.IsNullOrEmpty(prefix))
            prefix += "/";

        var results = new List<string>();
        string? continuationToken = null;

        do
        {
            var query = $"list-type=2&prefix={Uri.EscapeDataString(prefix)}&delimiter=/";
            if (continuationToken != null)
                query += $"&continuation-token={Uri.EscapeDataString(continuationToken)}";

            var uri = BuildUri($"?{query}");
            var request = CreateSignedRequest(HttpMethod.Get, uri, null);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response);

            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            var doc = XDocument.Parse(xml);
            var ns = doc.Root?.Name.Namespace ?? XNamespace.None;

            foreach (var commonPrefix in doc.Descendants(ns + "CommonPrefixes"))
            {
                var prefixValue = commonPrefix.Element(ns + "Prefix")?.Value;
                if (!string.IsNullOrEmpty(prefixValue))
                {
                    var folderName = prefixValue.TrimEnd('/');
                    if (folderName.Contains('/'))
                        folderName = folderName[(folderName.LastIndexOf('/') + 1)..];
                    results.Add(folderName);
                }
            }

            var isTruncated = doc.Descendants(ns + "IsTruncated").FirstOrDefault()?.Value == "true";
            continuationToken = isTruncated
                ? doc.Descendants(ns + "NextContinuationToken").FirstOrDefault()?.Value
                : null;

        } while (continuationToken != null);

        return results;
    }

    /// <summary>May need extra permissions and is not supported by every provider.</summary>
    public async Task<bool> CreateBucketAsync(string bucketName, CancellationToken cancellationToken = default)
    {
        try
        {
            var endpoint = _config.Endpoint!.TrimEnd('/');
            Uri uri;

            if (_config.PathStyle)
            {
                uri = new Uri($"{endpoint}/{bucketName}");
            }
            else
            {
                var baseUri = new Uri(endpoint);
                uri = new Uri($"{baseUri.Scheme}://{bucketName}.{baseUri.Host}/");
            }

            var request = CreateSignedRequest(HttpMethod.Put, uri, null);

            using var response = await _httpClient.SendAsync(request, cancellationToken);

            // 409 Conflict: the bucket already exists.
            if (response.StatusCode == HttpStatusCode.Conflict)
                return true;

            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}

public sealed class S3ObjectInfo
{
    public required string Key { get; init; }
    public required long Size { get; init; }
    public required string ETag { get; init; }
    public required DateTime LastModified { get; init; }
}

public readonly record struct UploadProgress(
    long BytesUploaded,
    long TotalBytes,
    string CurrentFile)
{
    public double Percentage => TotalBytes > 0 ? (double)BytesUploaded / TotalBytes : 0;
}

internal sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly long _totalLength;
    private readonly IProgress<UploadProgress>? _progress;
    private long _bytesRead;

    public ProgressStream(Stream inner, long totalLength, IProgress<UploadProgress>? progress)
    {
        _inner = inner;
        _totalLength = totalLength;
        _progress = progress;
    }

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _totalLength;
    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var bytesRead = _inner.Read(buffer, offset, count);
        _bytesRead += bytesRead;
        _progress?.Report(new UploadProgress(_bytesRead, _totalLength, ""));
        return bytesRead;
    }

    public override async Task<int> ReadAsync(
        byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        var bytesRead = await _inner.ReadAsync(buffer, offset, count, cancellationToken);
        _bytesRead += bytesRead;
        _progress?.Report(new UploadProgress(_bytesRead, _totalLength, ""));
        return bytesRead;
    }

    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
