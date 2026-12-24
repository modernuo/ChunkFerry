namespace ChunkFerry.SDK.Storage;

/// <summary>
/// Read-only buffered wrapper that also reads CRLF-terminated header lines, so a multipart body
/// can be parsed without ever holding more than one buffer of it.
/// </summary>
internal sealed class BufferedSource : Stream
{
    private const int MaxLineLength = 8192;
    private readonly Stream _inner;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _pos;
    private int _len;

    public BufferedSource(Stream inner) => _inner = inner;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        if (_pos == _len)
        {
            if (destination.Length >= _buffer.Length)
                return _inner.Read(destination);
            _len = _inner.Read(_buffer, 0, _buffer.Length);
            _pos = 0;
            if (_len == 0) return 0;
        }
        var n = Math.Min(destination.Length, _len - _pos);
        _buffer.AsSpan(_pos, n).CopyTo(destination);
        _pos += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (_pos == _len)
        {
            if (destination.Length >= _buffer.Length)
                return await _inner.ReadAsync(destination, cancellationToken);
            _len = await _inner.ReadAsync(_buffer.AsMemory(), cancellationToken);
            _pos = 0;
            if (_len == 0) return 0;
        }
        var n = Math.Min(destination.Length, _len - _pos);
        _buffer.AsSpan(_pos, n).CopyTo(destination.Span);
        _pos += n;
        return n;
    }

    /// <summary>Reads one line (terminator stripped); null at end of stream with nothing read.</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new List<byte>(80);
        while (true)
        {
            if (_pos == _len)
            {
                _len = await _inner.ReadAsync(_buffer.AsMemory(), cancellationToken);
                _pos = 0;
                if (_len == 0)
                    return line.Count == 0 ? null : throw new RangeNotSatisfiedException("Multipart response ended inside a header line");
            }
            var b = _buffer[_pos++];
            if (b == '\n')
            {
                if (line.Count > 0 && line[^1] == '\r') line.RemoveAt(line.Count - 1);
                return System.Text.Encoding.Latin1.GetString(line.ToArray());
            }
            line.Add(b);
            if (line.Count > MaxLineLength)
                throw new RangeNotSatisfiedException("Malformed multipart response: header line too long");
        }
    }
}

/// <summary>
/// Exposes exactly <c>length</c> bytes of an inner stream. Ending early is a protocol error
/// (<see cref="RangeNotSatisfiedException"/>), never a silently short part.
/// </summary>
internal sealed class LimitedStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private long _remaining;

    public LimitedStream(Stream inner, long length, bool leaveOpen)
    {
        _inner = inner;
        _remaining = length;
        _leaveOpen = leaveOpen;
    }

    public long Remaining => _remaining;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        if (_remaining == 0 || destination.Length == 0) return 0;
        var n = _inner.Read(destination[..(int)Math.Min(destination.Length, _remaining)]);
        return Account(n);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (_remaining == 0 || destination.Length == 0) return 0;
        var n = await _inner.ReadAsync(destination[..(int)Math.Min(destination.Length, _remaining)], cancellationToken);
        return Account(n);
    }

    private int Account(int n)
    {
        if (n == 0)
            throw new RangeNotSatisfiedException($"Response body ended {_remaining} bytes short of the announced range length");
        _remaining -= n;
        return n;
    }

    /// <summary>Consumes whatever the reader left unread so the underlying source is positioned after the part.</summary>
    public async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        var scratch = new byte[8192];
        while (_remaining > 0)
            _ = await ReadAsync(scratch.AsMemory(), cancellationToken); // any progress; throws on early EOF
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen) _inner.Dispose();
        base.Dispose(disposing);
    }
}
