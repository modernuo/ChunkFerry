using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using PatchSync.Common.Manifest;
using PatchSync.Common.Storage;
using PatchSync.SDK.Net;

namespace PatchSync.SDK.Storage;

/// <summary>
/// Storage provider for HTTP/HTTPS with byte-range request support.
/// Uses HTTP/2 when available for multiplexed connections.
/// </summary>
public sealed class HttpStorageProvider : IStorageProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly bool _supportsMultiRange;

    /// <summary>
    /// Creates a new HTTP storage provider.
    /// </summary>
    /// <param name="baseUrl">Base URL for all requests (a trailing slash is added if missing).</param>
    /// <param name="supportsMultiRange">Whether the server supports multi-range requests.</param>
    // RS0026: the two constructors differ in their first (required) parameter's type, so no call is ambiguous.
#pragma warning disable RS0026
    public HttpStorageProvider(Uri baseUrl, bool supportsMultiRange = false)
#pragma warning restore RS0026
    {
        BaseUrl = NormalizeBaseUrl(baseUrl);
        _supportsMultiRange = supportsMultiRange;

        var handler = new SocketsHttpHandler
        {
            // Enable HTTP/2 for multiplexed connections
            EnableMultipleHttp2Connections = true,
            // Connection pooling for CDN efficiency
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 10,
            // Range responses must be raw bytes; never decompress transparently
            AutomaticDecompression = DecompressionMethods.None
        };

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = BaseUrl,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromMinutes(30)
        };

        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("PatchSync", GetVersion()));

        _ownsClient = true;
    }

    /// <summary>
    /// Creates a new HTTP storage provider with a custom HttpClient.
    /// The client should not apply automatic decompression.
    /// </summary>
#pragma warning disable RS0026
    public HttpStorageProvider(HttpClient httpClient, bool supportsMultiRange = false)
#pragma warning restore RS0026
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        BaseUrl = NormalizeBaseUrl(
            httpClient.BaseAddress ?? throw new ArgumentException("HttpClient must have BaseAddress set"));
        _supportsMultiRange = supportsMultiRange;
        _ownsClient = false;
    }

    /// <inheritdoc />
    public Uri BaseUrl { get; }

    /// <inheritdoc />
    public bool SupportsMultiRange => _supportsMultiRange;

    private static Uri NormalizeBaseUrl(Uri baseUrl)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var text = baseUrl.OriginalString;
        return text.EndsWith('/') ? baseUrl : new Uri(text + "/", baseUrl.IsAbsoluteUri ? UriKind.Absolute : UriKind.Relative);
    }

    private static string GetVersion()
    {
        var version = typeof(HttpStorageProvider).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(version))
            return "0.0.0";
        // Drop SourceLink build metadata (+commit) and anything not valid in a product version token
        var plus = version.IndexOf('+');
        if (plus >= 0) version = version.Substring(0, plus);
        return version.Any(c => c <= ' ' || c == '/' || c == '(' || c == ')') ? "0.0.0" : version;
    }

    private HttpRequestMessage CreateRequest(string path)
        => new(HttpMethod.Get, BuildUri(path));

    /// <summary>
    /// Builds the request URI for a storage-relative path. Manifest-supplied paths must stay under
    /// <see cref="BaseUrl"/>: rooted/absolute input is rejected and each segment is escaped, so
    /// '#', '?' and '%' can never alter the URI structure.
    /// </summary>
    private Uri BuildUri(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var relative = path.Length > 0 && path[0] == '/' ? path.Substring(1) : path;
        if (!ManifestPath.IsValid(relative, out var reason))
            throw new UnsafeManifestPathException(path, reason!);

        var escaped = string.Join("/", relative.Split('/').Select(Uri.EscapeDataString));
        var uri = new Uri(BaseUrl, escaped);

        if (!string.Equals(uri.Scheme, BaseUrl.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Authority, BaseUrl.Authority, StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith(BaseUrl.AbsolutePath, StringComparison.Ordinal))
            throw new UnsafeManifestPathException(path, "resolves outside the storage base URL");

        return uri;
    }

    /// <inheritdoc />
    public async Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(path);
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            EnsureSuccessOrTransient(response);
            if (response.Content.Headers.ContentEncoding.Any(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Response has a Content-Encoding; PatchSync files are served as raw bytes.");
            return await WrapAsync(response, cancellationToken);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<Stream> GetRangeAsync(
        string path,
        long offset,
        long length,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(path);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));

        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            ValidateSingleRange(response, offset, length);
            return await WrapAsync(response, cancellationToken);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Like <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/>, but 408, 429 and 5xx become a
    /// <see cref="TransientHttpException"/> carrying Retry-After so callers can back off.
    /// </summary>
    private static void EnsureSuccessOrTransient(HttpResponseMessage response)
    {
        if (RetryPolicy.IsTransientStatus(response.StatusCode))
        {
            TimeSpan? retryAfter = null;
            var header = response.Headers.RetryAfter;
            if (header?.Delta is { } delta) retryAfter = delta;
            else if (header?.Date is { } date) retryAfter = date - DateTimeOffset.UtcNow;
            if (retryAfter < TimeSpan.Zero) retryAfter = TimeSpan.Zero;
            throw new TransientHttpException(response.StatusCode, retryAfter);
        }
        response.EnsureSuccessStatusCode();
    }

    private static void ValidateSingleRange(HttpResponseMessage response, long offset, long length)
    {
        var last = offset + length - 1;

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            if (response.StatusCode == HttpStatusCode.OK)
                throw new RangeNotSatisfiedException(
                    $"Range request bytes={offset}-{last} was answered with 200 (full body); expected 206.");
            EnsureSuccessOrTransient(response);
            throw new RangeNotSatisfiedException(
                $"Range request bytes={offset}-{last} was answered with {(int)response.StatusCode}; expected 206.");
        }

        RejectContentEncoding(response);

        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.From != offset || contentRange.To != last)
            throw new RangeNotSatisfiedException(
                $"Requested bytes {offset}-{last} but server returned Content-Range '{contentRange}'.");

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value != length)
            throw new RangeNotSatisfiedException(
                $"Requested {length} bytes but Content-Length is {contentLength.Value}.");
    }

    private static void RejectContentEncoding(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentEncoding.Any(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase)))
            throw new RangeNotSatisfiedException("Range response has a Content-Encoding; byte offsets would not match.");
    }

    private static async Task<Stream> WrapAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var inner = await response.Content.ReadAsStreamAsync(cancellationToken);
        return new ResponseStream(inner, response);
    }

    /// <summary>Forwards reads to the response body and disposes the response with it.</summary>
    private sealed class ResponseStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;

        public ResponseStream(Stream inner, HttpResponseMessage response)
        {
            _inner = inner;
            _response = response;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _response.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RangePart> GetRangesAsync(
        string path,
        IReadOnlyList<ByteRange> ranges,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        foreach (var r in ranges)
        {
            if (r.Offset < 0 || r.Length <= 0 || r.Offset > long.MaxValue - r.Length)
                throw new ArgumentException($"Invalid range {r}", nameof(ranges));
        }

        if (ranges.Count == 0)
            yield break;

        if (_supportsMultiRange && ranges.Count > 1)
        {
            await foreach (var part in GetRangesInOneRequestAsync(path, ranges, cancellationToken))
                yield return part;
            yield break;
        }

        // One request per range, sequentially; the body is released when the consumer advances.
        foreach (var range in ranges)
        {
            await using var body = await GetRangeAsync(path, range.Offset, range.Length, cancellationToken);
            yield return new RangePart(range.Offset, range.Length, body);
        }
    }

    private async IAsyncEnumerable<RangePart> GetRangesInOneRequestAsync(
        string path,
        IReadOnlyList<ByteRange> ranges,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = CreateRequest(path);
        var rangeHeader = new RangeHeaderValue();
        foreach (var range in ranges)
            rangeHeader.Ranges.Add(new RangeItemHeaderValue(range.Offset, range.End - 1));
        request.Headers.Range = rangeHeader;
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            if (response.StatusCode == HttpStatusCode.OK)
                throw new RangeNotSatisfiedException("Multi-range request was answered with 200 (full body); expected 206.");
            EnsureSuccessOrTransient(response);
            throw new RangeNotSatisfiedException(
                $"Multi-range request was answered with {(int)response.StatusCode}; expected 206.");
        }

        RejectContentEncoding(response);

        var coverage = new RangeCoverage(ranges);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);

        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "multipart/byteranges", StringComparison.OrdinalIgnoreCase))
        {
            var boundary = response.Content.Headers.ContentType!.Parameters
                .FirstOrDefault(p => string.Equals(p.Name, "boundary", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
            if (string.IsNullOrEmpty(boundary))
                throw new RangeNotSatisfiedException("Missing boundary in multipart response");

            await foreach (var part in MultipartByteRangesReader.ReadAsync(stream, boundary, coverage.MaxTotalBytes, cancellationToken))
            {
                coverage.Accept(part.Offset, part.Length);
                yield return part;
            }
        }
        else
        {
            // A single 206 part, e.g. a server that merged everything into one range.
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange is not { From: { } from, To: { } to } || from < 0 || to < from || to == long.MaxValue
                || !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
                throw new RangeNotSatisfiedException($"206 response has no usable Content-Range ('{contentRange}').");
            var length = to - from + 1;
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value != length)
                throw new RangeNotSatisfiedException($"Content-Range covers {length} bytes but Content-Length is {contentLength.Value}.");

            coverage.Accept(from, length);
            using var body = new LimitedStream(stream, length, leaveOpen: true);
            yield return new RangePart(from, length, body);
            await body.DrainAsync(cancellationToken);
            if (await stream.ReadAsync(new byte[1], cancellationToken) != 0)
                throw new RangeNotSatisfiedException("206 response body is longer than its Content-Range.");
        }

        coverage.Complete();
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
