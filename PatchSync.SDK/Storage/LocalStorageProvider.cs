using System.Runtime.CompilerServices;
using PatchSync.Common.Storage;

namespace PatchSync.SDK.Storage;

/// <summary>
/// Storage provider backed by local file system.
/// Useful for testing and offline scenarios.
/// </summary>
public sealed class LocalStorageProvider : IStorageProvider
{
    private readonly string _basePath;

    /// <summary>
    /// Creates a local storage provider.
    /// </summary>
    /// <param name="basePath">Base directory for all file paths.</param>
    public LocalStorageProvider(string basePath)
    {
        _basePath = Path.GetFullPath(basePath);
        BaseUrl = new Uri(new Uri(_basePath).AbsoluteUri);
    }

    /// <inheritdoc />
    public Uri BaseUrl { get; }

    /// <inheritdoc />
    public bool SupportsMultiRange => true;

    /// <inheritdoc />
    public Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = GetFullPath(path);
        var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return Task.FromResult<Stream>(stream);
    }

    /// <inheritdoc />
    public Task<Stream> GetRangeAsync(
        string path,
        long offset,
        long length,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = GetFullPath(path);

        // Read the range into memory
        using var fs = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        fs.Position = offset;

        var buffer = new byte[length];
        int totalRead = 0;

        while (totalRead < length)
        {
            int bytesRead = fs.Read(buffer, totalRead, (int)(length - totalRead));
            if (bytesRead == 0)
                throw new EndOfStreamException($"Unexpected end of file at offset {offset + totalRead}");
            totalRead += bytesRead;
        }

        return Task.FromResult<Stream>(new MemoryStream(buffer, writable: false));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RangePart> GetRangesAsync(
        string path,
        IReadOnlyList<ByteRange> ranges,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0) yield break;
        var fullPath = GetFullPath(path);

        foreach (var range in ranges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (range.Offset < 0 || range.Length <= 0)
                throw new ArgumentException($"Invalid range {range}", nameof(ranges));

            var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096,
                FileOptions.Asynchronous);
            Stream? slice = null;
            try
            {
                if (range.End > file.Length)
                    throw new EndOfStreamException($"Range {range.Offset}-{range.End - 1} is past the end of {path}");
                file.Position = range.Offset;
                slice = new LimitedStream(file, range.Length, leaveOpen: false);
            }
            finally
            {
                if (slice is null) await file.DisposeAsync();
            }

            await using (slice)
                yield return new RangePart(range.Offset, range.Length, slice);
        }
    }

    private string GetFullPath(string relativePath)
    {
        // Normalize path separators
        relativePath = relativePath.Replace('/', Path.DirectorySeparatorChar);

        // Remove leading separator if present
        if (relativePath.StartsWith(Path.DirectorySeparatorChar))
            relativePath = relativePath[1..];

        var fullPath = Path.GetFullPath(Path.Combine(_basePath, relativePath));

        // Security check: ensure path is within base path
        var prefix = _basePath.EndsWith(Path.DirectorySeparatorChar) ? _basePath : _basePath + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(prefix, comparison))
            throw new UnauthorizedAccessException($"Path escapes base directory: {relativePath}");

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"File not found: {relativePath}", fullPath);

        return fullPath;
    }
}
