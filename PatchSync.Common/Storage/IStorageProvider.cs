namespace PatchSync.Common.Storage;

/// <summary>
/// Abstraction for downloading files from remote storage (CDN, S3, etc.).
/// </summary>
public interface IStorageProvider
{
    /// <summary>
    /// Downloads a complete file.
    /// </summary>
    /// <param name="path">Relative path to the file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Stream containing the file contents.</returns>
    Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a byte range from a file.
    /// </summary>
    /// <param name="path">Relative path to the file.</param>
    /// <param name="offset">Start byte offset (inclusive).</param>
    /// <param name="length">Number of bytes to download.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Stream containing the requested bytes.</returns>
    Task<Stream> GetRangeAsync(
        string path,
        long offset,
        long length,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads byte ranges of a file. The returned parts are non-overlapping, may arrive in any
    /// order and may include gap bytes between requested ranges that the server merged; their union
    /// covers every requested range. Providers never reorder bytes inside a part. A server that
    /// answers with the full body (200) or bytes outside the requested spans is an error.
    /// </summary>
    /// <param name="path">Relative path to the file.</param>
    /// <param name="ranges">Non-empty ranges to download.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    IAsyncEnumerable<RangePart> GetRangesAsync(
        string path,
        IReadOnlyList<ByteRange> ranges,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether this provider supports multi-range requests (RFC 7233).
    /// </summary>
    bool SupportsMultiRange { get; }

    /// <summary>
    /// Base URL for this storage provider.
    /// </summary>
    Uri BaseUrl { get; }
}

/// <summary>
/// Progress information for downloads.
/// </summary>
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
/// One contiguous run of bytes delivered for a range request. <see cref="Body"/> is valid only
/// until the enumerator that produced it advances.
/// </summary>
public readonly record struct RangePart(long Offset, long Length, Stream Body);
