using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ChunkFerry.Common.Storage;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>How the fake host answers Range requests.</summary>
public enum CdnRangeMode
{
    /// <summary>R2/S3-like: one range gives 206; a multi-range request is answered for the first range only.</summary>
    SingleRange,
    /// <summary>206 multipart/byteranges, one part per range, in request order.</summary>
    MultiRange,
    /// <summary>Merges ranges whose gap is at most 1 KiB and emits the parts in reverse order; one merged range is a plain 206.</summary>
    MultiRangeCoalescing,
    /// <summary>200 with the full body.</summary>
    IgnoresRanges
}

/// <param name="Path">Request path relative to the host root, unescaped, no leading slash.</param>
/// <param name="Ranges">Ranges asked for (empty for a plain GET).</param>
/// <param name="BytesServed">File bytes in the response body (gap bytes included, multipart framing excluded).</param>
public sealed record CdnRequest(string Path, IReadOnlyList<ByteRange> Ranges, long BytesServed);

/// <summary>A failure injected into one response.</summary>
public abstract record CdnFault
{
    public sealed record Status(HttpStatusCode Code, TimeSpan? RetryAfter = null) : CdnFault;
    /// <summary>Announce the full Content-Length but deliver only this many body bytes.</summary>
    public sealed record TruncateAfter(long Bytes) : CdnFault;
    /// <summary>Gzip the body and say so in Content-Encoding.</summary>
    public sealed record ContentEncodingGzip : CdnFault;
    /// <summary>Send the headers and this many body bytes, then nothing more until the client gives up.</summary>
    public sealed record StallAfter(long Bytes) : CdnFault;
    /// <summary>Deliver the body <paramref name="Bytes"/> at a time, waiting <paramref name="Interval"/> before each write.</summary>
    public sealed record Trickle(int Bytes, TimeSpan Interval) : CdnFault;
}

/// <summary>
/// In-process emulation of a static CDN serving a directory, with the range behaviours real
/// hosts have. Shared by <see cref="FakeCdnHandler"/> (no sockets) and <see cref="LoopbackCdnHost"/>.
/// </summary>
public sealed class FakeCdn
{
    public const string Boundary = "fakecdn-boundary-7d3f";
    private const long CoalesceGap = 1024;

    private readonly string _root;
    private readonly CdnRangeMode _mode;
    private readonly object _gate = new();
    private readonly List<CdnRequest> _requests = new();
    private long _bytesServed;

    public FakeCdn(string rootDirectory, CdnRangeMode mode)
    {
        _root = Path.GetFullPath(rootDirectory);
        _mode = mode;
    }

    /// <summary>Called with each request and its zero-based index; return a fault to inject.</summary>
    public Func<CdnRequest, int, CdnFault?>? Faults { get; set; }

    public IReadOnlyList<CdnRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public CdnRangeMode Mode => _mode;

    public long BytesServed
    {
        get { lock (_gate) return _bytesServed; }
    }

    public long BytesServedUnder(string pathPrefix)
    {
        lock (_gate) return _requests.Where(r => r.Path.StartsWith(pathPrefix, StringComparison.Ordinal)).Sum(r => r.BytesServed);
    }

    public HttpResponseMessage Handle(HttpRequestMessage request)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimStart('/');
        var requested = ParseRanges(request.Headers.Range, out var rawRanges);
        var full = Path.GetFullPath(Path.Combine(_root, path));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            return Finish(request, path, requested, 0, new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) }, null);

        var data = File.ReadAllBytes(full);
        var ranges = Resolve(rawRanges, data.Length);
        if (rawRanges.Count > 0 && ranges is null)
        {
            var unsatisfiable = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
            unsatisfiable.Content.Headers.ContentRange = new ContentRangeHeaderValue(data.Length);
            return Finish(request, path, requested, 0, unsatisfiable, null);
        }

        HttpResponseMessage response;
        long served;
        if (ranges is null || _mode == CdnRangeMode.IgnoresRanges)
        {
            response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            served = data.Length;
        }
        else
        {
            (response, served) = BuildPartial(data, ranges);
        }

        return Finish(request, path, requested, served, response, data);
    }

    private HttpResponseMessage Finish(HttpRequestMessage http, string path, IReadOnlyList<ByteRange> ranges, long served, HttpResponseMessage response, byte[]? data)
    {
        CdnRequest record;
        int index;
        lock (_gate)
        {
            index = _requests.Count;
            record = new CdnRequest(path, ranges, served);
            _requests.Add(record);
        }

        var fault = Faults?.Invoke(record, index);
        switch (fault)
        {
            case CdnFault.Status status:
                response.Dispose();
                response = new HttpResponseMessage(status.Code) { Content = new ByteArrayContent([]) };
                if (status.RetryAfter is { } retry) response.Headers.RetryAfter = new RetryConditionHeaderValue(retry);
                served = 0;
                break;
            case CdnFault.TruncateAfter truncate:
                {
                    var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    var truncated = new TruncatedContent(bytes, Math.Min(truncate.Bytes, bytes.Length));
                    CopyContentHeaders(response.Content, truncated);
                    truncated.Headers.ContentLength = bytes.Length;
                    response.Content = truncated;
                    served = Math.Min(served, truncate.Bytes);
                    break;
                }
            case CdnFault.ContentEncodingGzip:
                {
                    var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    using var ms = new MemoryStream();
                    using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                        gz.Write(bytes);
                    var encoded = new ByteArrayContent(ms.ToArray());
                    CopyContentHeaders(response.Content, encoded);
                    encoded.Headers.ContentLength = null;
                    encoded.Headers.ContentEncoding.Add("gzip");
                    response.Content = encoded;
                    break;
                }
            case CdnFault.StallAfter stall:
                {
                    var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    var paced = new PacedContent(bytes, bytes.Length, TimeSpan.Zero, Math.Min(stall.Bytes, bytes.Length));
                    CopyContentHeaders(response.Content, paced);
                    response.Content = paced;
                    served = Math.Min(served, stall.Bytes);
                    break;
                }
            case CdnFault.Trickle trickle:
                {
                    var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    var paced = new PacedContent(bytes, trickle.Bytes, trickle.Interval, bytes.Length);
                    CopyContentHeaders(response.Content, paced);
                    response.Content = paced;
                    break;
                }
        }

        lock (_gate)
        {
            _requests[index] = record with { BytesServed = served };
            _bytesServed += served;
        }
        return response;
    }

    private static void CopyContentHeaders(HttpContent from, HttpContent to)
    {
        foreach (var h in from.Headers.Where(h => !h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            to.Headers.TryAddWithoutValidation(h.Key, h.Value);
    }

    private static IReadOnlyList<ByteRange> ParseRanges(RangeHeaderValue? header, out List<(long? From, long? To)> raw)
    {
        raw = new();
        if (header is null) return [];
        foreach (var item in header.Ranges)
            raw.Add((item.From, item.To));
        return raw.Where(r => r.From.HasValue && r.To.HasValue)
            .Select(r => new ByteRange(r.From!.Value, r.To!.Value - r.From.Value + 1)).ToList();
    }

    /// <summary>Clamps to the file; null when any range starts past the end or there are no ranges.</summary>
    private static List<(long From, long To)>? Resolve(List<(long? From, long? To)> raw, long size)
    {
        if (raw.Count == 0) return null;
        var result = new List<(long, long)>();
        foreach (var (from, to) in raw)
        {
            long start = from ?? Math.Max(0, size - (to ?? 0));
            long end = from is null ? size - 1 : Math.Min(to ?? size - 1, size - 1);
            if (start >= size || end < start) return null;
            result.Add((start, end));
        }
        return result;
    }

    private (HttpResponseMessage Response, long Served) BuildPartial(byte[] data, List<(long From, long To)> ranges)
    {
        List<(long From, long To)> parts;
        if (_mode == CdnRangeMode.SingleRange)
        {
            parts = [ranges[0]];
        }
        else if (_mode == CdnRangeMode.MultiRangeCoalescing)
        {
            parts = new();
            foreach (var r in ranges.OrderBy(r => r.From))
            {
                if (parts.Count > 0 && r.From - parts[^1].To - 1 <= CoalesceGap)
                    parts[^1] = (parts[^1].From, Math.Max(parts[^1].To, r.To));
                else
                    parts.Add(r);
            }
            parts.Reverse();
        }
        else
        {
            parts = ranges;
        }

        var served = parts.Sum(p => p.To - p.From + 1);
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent);
        if (parts.Count == 1)
        {
            var (from, to) = parts[0];
            response.Content = new ByteArrayContent(data, (int)from, (int)(to - from + 1));
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            return (response, served);
        }

        using var body = new MemoryStream();
        void Write(string text) => body.Write(Encoding.ASCII.GetBytes(text));
        foreach (var (from, to) in parts)
        {
            Write($"--{Boundary}\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {from}-{to}/{data.Length}\r\n\r\n");
            body.Write(data, (int)from, (int)(to - from + 1));
            Write("\r\n");
        }
        Write($"--{Boundary}--\r\n");
        response.Content = new ByteArrayContent(body.ToArray());
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/byteranges; boundary={Boundary}");
        return (response, served);
    }

    /// <summary>
    /// Serves <c>bytes</c> in writes of <c>chunk</c> bytes, <c>interval</c> apart, and blocks (until the reader's token
    /// is cancelled) once <c>stallAt</c> bytes are out. Streams lazily both in-process and over a socket.
    /// </summary>
    private sealed class PacedContent(byte[] bytes, int chunk, TimeSpan interval, long stallAt) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new PacedStream(bytes, chunk, interval, stallAt));

        protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var source = new PacedStream(bytes, chunk, interval, stallAt);
            var buffer = new byte[Math.Max(1, chunk)];
            int n;
            while ((n = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    private sealed class PacedStream(byte[] bytes, int chunk, TimeSpan interval, long stallAt) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= bytes.Length || buffer.Length == 0) return 0;
            if (_position >= stallAt)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            if (interval > TimeSpan.Zero) await Task.Delay(interval, cancellationToken);
            var n = (int)Math.Min(Math.Min(buffer.Length, chunk), Math.Min(bytes.Length, stallAt) - _position);
            bytes.AsMemory((int)_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }
    }

    private sealed class TruncatedContent(byte[] bytes, long limit) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(bytes, 0, (int)limit);

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }
}
