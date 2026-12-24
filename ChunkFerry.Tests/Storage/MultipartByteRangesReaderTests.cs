using System.Text;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Storage;

public class MultipartByteRangesReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Body(string boundary, string preamble, params (long From, long To, byte[] Data)[] parts)
    {
        using var ms = new MemoryStream();
        void W(string t) => ms.Write(Encoding.ASCII.GetBytes(t));
        W(preamble);
        foreach (var (from, to, data) in parts)
        {
            W($"--{boundary}\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {from}-{to}/1000000\r\n\r\n");
            ms.Write(data);
            W("\r\n");
        }
        W($"--{boundary}--\r\n");
        return ms.ToArray();
    }

    private static byte[] Bytes(int n, byte seed) => Enumerable.Range(0, n).Select(i => (byte)(seed + i)).ToArray();

    [Fact]
    public async Task MultipartReader_ParsesPartsInServerOrder()
    {
        var a = Bytes(5, 1);
        var b = Bytes(3, 100);
        using var stream = new MemoryStream(Body("B", "", (500, 504, a), (10, 12, b)));

        var parts = await RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 1000, Ct));

        Assert.Equal(2, parts.Count);
        Assert.Equal(500L, parts[0].Offset);
        Assert.Equal(a, parts[0].Data);
        Assert.Equal(10L, parts[1].Offset);
        Assert.Equal(b, parts[1].Data);
    }

    [Fact]
    public async Task MultipartReader_HandlesQuotedBoundaryAndCRLFPreamble()
    {
        // The caller strips quotes from the header parameter; the preamble is skipped.
        var a = Bytes(4, 7);
        using var stream = new MemoryStream(Body("sep=ar:ator", "\r\nthis is a preamble\r\n", (0, 3, a)));

        var parts = await RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "sep=ar:ator", 100, Ct));

        var part = Assert.Single(parts);
        Assert.Equal(0L, part.Offset);
        Assert.Equal(a, part.Data);
    }

    [Fact]
    public async Task MultipartReader_Throws_OnMissingContentRange()
    {
        var text = "--B\r\nContent-Type: application/octet-stream\r\n\r\nabcd\r\n--B--\r\n";
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 100, Ct)));
    }

    [Fact]
    public async Task MultipartReader_Throws_WhenPartsExceedMaxTotalBytes()
    {
        using var stream = new MemoryStream(Body("B", "", (0, 4, Bytes(5, 1)), (10, 14, Bytes(5, 1))));

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 9, Ct)));
    }

    [Fact]
    public async Task MultipartReader_Throws_OnTruncatedPart()
    {
        var full = Body("B", "", (0, 9, Bytes(10, 1)));
        using var stream = new MemoryStream(full, 0, full.Length - 20); // cut inside the body

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 100, Ct)));
    }

    [Fact]
    public async Task MultipartReader_Throws_OnMissingClosingDelimiter()
    {
        var full = Body("B", "", (0, 3, Bytes(4, 1)));
        using var stream = new MemoryStream(full, 0, full.Length - "--B--\r\n".Length);

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 100, Ct)));
    }

    [Theory]
    [InlineData("bytes 0-9223372036854775807/*")]
    [InlineData("bytes 9223372036854775807-9223372036854775807/*")]
    [InlineData("bytes 5-4/*")]
    public async Task MultipartReader_Throws_OnOverflowingOrInvertedContentRange(string contentRange)
    {
        var text = $"--B\r\nContent-Range: {contentRange}\r\n\r\nabcd\r\n--B--\r\n";
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 100, Ct)));
    }

    [Fact]
    public async Task MultipartReader_ParsesBinaryDataContainingTheBoundary()
    {
        var data = Encoding.ASCII.GetBytes("xx\r\n--B\r\nContent-Range: bytes 0-1/9\r\n\r\n--B--\r\nyy");
        using var stream = new MemoryStream(Body("B", "", (0, data.Length - 1, data), (100, 101, Bytes(2, 3))));

        var parts = await RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 1000, Ct));

        Assert.Equal(2, parts.Count);
        Assert.Equal(data, parts[0].Data);
    }

    [Fact]
    public async Task MultipartReader_Throws_OnOversizedPreamble()
    {
        var preamble = string.Concat(Enumerable.Repeat(new string('x', 98) + "\r\n", 700));
        var text = preamble + "--B\r\nContent-Range: bytes 0-0/9\r\n\r\na\r\n--B--\r\n";
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));

        await Assert.ThrowsAsync<RangeNotSatisfiedException>(
            () => RangePartCollector.CollectAsync(MultipartByteRangesReader.ReadAsync(stream, "B", 100, Ct)));
    }

    [Fact]
    public async Task MultipartReader_SkipsUnreadPartBytes_WhenEnumeratorAdvances()
    {
        var a = Bytes(5000, 1);
        var b = Bytes(4, 50);
        using var stream = new MemoryStream(Body("B", "", (0, 4999, a), (6000, 6003, b)));

        var seen = new List<long>();
        await foreach (var part in MultipartByteRangesReader.ReadAsync(stream, "B", 10000, Ct))
        {
            seen.Add(part.Offset);
            if (part.Offset == 6000)
            {
                var buf = new byte[4];
                await part.Body.ReadExactlyAsync(buf, Ct);
                Assert.Equal(b, buf);
            }
        }

        Assert.Equal(new long[] { 0, 6000 }, seen);
    }

    [Fact]
    public async Task MultipartReader_StreamsWithoutBufferingTheBody()
    {
        // A 64 MiB part is served from a generated stream; the reader must never ask for it all up front.
        const long size = 64L * 1024 * 1024;
        var source = new GeneratedBodyStream("B", size);
        long consumed = 0;

        await foreach (var part in MultipartByteRangesReader.ReadAsync(source, "B", size, Ct))
        {
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await part.Body.ReadAsync(buf, Ct)) > 0)
            {
                consumed += n;
                Assert.True(source.Produced - consumed < 1024 * 1024, "reader ran far ahead of the consumer");
            }
        }

        Assert.Equal(size, consumed);
    }

    private sealed class GeneratedBodyStream : Stream
    {
        private readonly byte[] _head;
        private readonly byte[] _tail = Encoding.ASCII.GetBytes("\r\n--B--\r\n");
        private readonly long _size;
        private long _pos;

        public GeneratedBodyStream(string boundary, long size)
        {
            _size = size;
            _head = Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Range: bytes 0-{size - 1}/{size}\r\n\r\n");
        }

        public long Produced => _pos;
        private long Total => _head.Length + _size + _tail.Length;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, Total - _pos);
            for (var i = 0; i < n; i++)
            {
                var p = _pos + i;
                buffer[offset + i] = p < _head.Length ? _head[p]
                    : p < _head.Length + _size ? (byte)p
                    : _tail[p - _head.Length - _size];
            }
            _pos += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
