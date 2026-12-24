using System.Buffers;

namespace ChunkFerry.SDK.Storage;

/// <summary>
/// Fails a read that makes no progress within the idle timeout. Response bodies are read after
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/>, where <see cref="HttpClient.Timeout"/> no longer applies, so
/// without this a server that stalls mid-body hangs the patch.
/// </summary>
/// <remarks>
/// A timeout surfaces like an <see cref="HttpClient"/> timeout (a <see cref="TaskCanceledException"/> wrapping a
/// <see cref="TimeoutException"/>, thrown while the caller's token is not cancelled), which the retry policy treats as
/// transient. The caller's own cancellation is rethrown unchanged.
/// </remarks>
internal sealed class IdleTimeoutStream : Stream
{
    private readonly Stream _inner;
    private readonly TimeSpan _timeout;

    public IdleTimeoutStream(Stream inner, TimeSpan timeout)
    {
        _inner = inner;
        _timeout = timeout;
    }

    public static TaskCanceledException TimeoutError(string message, Exception? inner = null) =>
        new(message, new TimeoutException(message, inner));

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    // Synchronous reads cannot be cancelled, so they run through the async path to keep the timeout.
    public override int Read(Span<byte> buffer)
    {
        if (_timeout == Timeout.InfiniteTimeSpan) return _inner.Read(buffer);
        var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            var n = ReadAsync(rented.AsMemory(0, buffer.Length), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            rented.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_timeout == Timeout.InfiniteTimeSpan || buffer.Length == 0)
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(_timeout);
        try
        {
            return await _inner.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
        }
        // Some transports report a cancelled read as an IOException.
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                   && idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw TimeoutError($"The response body made no progress for {_timeout.TotalSeconds:0.###} s.", ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
