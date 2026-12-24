using ChunkFerry.CLI.Storage;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.Publishing;

/// <summary>
/// An <see cref="IUploadTarget"/> that writes objects as files under a folder, laid out as a CDN would serve them
/// (<c>publish --target dir:&lt;path&gt;</c>, quickstart and tests). Every remote path is checked with
/// <see cref="ManifestPath.Resolve"/>, so nothing is written outside the folder. Each object is written to a temporary
/// file and moved into place, so a reader never sees a partial object.
/// </summary>
public sealed class LocalDirectorySink : IUploadTarget
{
    public LocalDirectorySink(string root) => Root = Path.GetFullPath(root);

    public string Root { get; }

    /// <summary>The file an object is stored in.</summary>
    /// <exception cref="UnsafeManifestPathException">The path is not a safe relative path inside <see cref="Root"/>.</exception>
    public string PathOf(string remotePath) => ManifestPath.Resolve(Root, remotePath);

    public Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct)
    {
        var file = new FileInfo(PathOf(remotePath));
        return Task.FromResult<(long, string)?>(file.Exists
            ? (file.Length, $"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}")
            : null);
    }

    public async Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct)
    {
        var destination = PathOf(item.RemotePath);
        await WriteAtomicallyAsync(destination, async stream =>
        {
            await using var source = File.OpenRead(item.LocalPath);
            await source.CopyToAsync(stream, ct);
        });
        var length = new FileInfo(destination).Length;
        progress?.Report(new UploadProgress(length, length, item.RemotePath));
    }

    public async Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct)
    {
        var file = new FileInfo(PathOf(remotePath));
        if (!file.Exists) return null;
        if (file.Length > maxBytes)
            throw new IOException($"'{file.FullName}' is {file.Length} bytes; at most {maxBytes} are read.");
        return await File.ReadAllBytesAsync(file.FullName, ct);
    }

    public Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct) =>
        WriteAtomicallyAsync(PathOf(remotePath), stream => stream.WriteAsync(data, ct).AsTask());

    private static async Task WriteAtomicallyAsync(string destination, Func<Stream, Task> write)
    {
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await write(stream);
            File.Move(temp, destination, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
