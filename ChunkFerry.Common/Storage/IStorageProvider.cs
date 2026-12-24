namespace ChunkFerry.Common.Storage;

/// <summary>
/// Read access to remote storage (CDN, S3, etc.).
/// </summary>
public interface IStorageProvider
{
    /// <summary>
    /// Downloads a whole file.
    /// </summary>
    /// <param name="path">Path relative to <see cref="BaseUrl"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads one byte range of a file.
    /// </summary>
    /// <param name="path">Path relative to <see cref="BaseUrl"/>.</param>
    /// <param name="offset">Start byte offset (inclusive).</param>
    /// <param name="length">Number of bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Stream> GetRangeAsync(
        string path,
        long offset,
        long length,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads byte ranges of a file. Parts are non-overlapping, may arrive in any order and may
    /// include gap bytes the server merged; together they cover every requested range. A full-body
    /// (200) answer or bytes outside the requested spans is an error.
    /// </summary>
    /// <param name="path">Path relative to <see cref="BaseUrl"/>.</param>
    /// <param name="ranges">Non-empty ranges to download.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    IAsyncEnumerable<RangePart> GetRangesAsync(
        string path,
        IReadOnlyList<ByteRange> ranges,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the provider supports multi-range requests (RFC 7233).
    /// </summary>
    bool SupportsMultiRange { get; }

    /// <summary>
    /// Base URL that paths are resolved against.
    /// </summary>
    Uri BaseUrl { get; }
}

internal readonly record struct DownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double BytesPerSecond,
    string CurrentFile);

/// <summary>
/// A byte range in a file.
/// </summary>
public readonly record struct ByteRange(long Offset, long Length)
{
    /// <summary>Exclusive end offset.</summary>
    public long End => Offset + Length;
}

/// <summary>
/// One contiguous run of bytes from a range request. <see cref="Body"/> is valid only until the
/// enumerator that produced it advances.
/// </summary>
public readonly record struct RangePart(long Offset, long Length, Stream Body);
