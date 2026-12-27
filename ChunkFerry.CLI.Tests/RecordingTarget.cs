using System.Security.Cryptography;
using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Storage;

namespace ChunkFerry.CLI.Tests;

/// <summary>An in-memory upload target: records every write in order, with the exact bytes and headers.</summary>
internal sealed class RecordingTarget : IUploadTarget
{
    public List<(string Path, string ContentType, string CacheControl, byte[] Data)> Log { get; } = [];

    /// <summary>The remote as it stands: the last bytes written to each path.</summary>
    public Dictionary<string, byte[]> Remote { get; } = new();

    /// <summary>When set, an upload whose path it returns an exception for throws that exception and writes nothing.</summary>
    public Func<string, Exception?>? FailOn { get; set; }

    public Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct) =>
        Task.FromResult<(long, string)?>(Remote.TryGetValue(remotePath, out var b) ? (b.Length, Convert.ToHexStringLower(MD5.HashData(b))) : null);

    public Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct) =>
        UploadBytesAsync(item.RemotePath, File.ReadAllBytes(item.LocalPath), item.ContentType, item.CacheControl, ct);

    public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) =>
        Task.FromResult(Remote.TryGetValue(remotePath, out var b) ? b : null);

    public Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
    {
        if (FailOn?.Invoke(remotePath) is { } failure) throw failure;
        Log.Add((remotePath, contentType, cacheControl, data));
        Remote[remotePath] = data;
        return Task.CompletedTask;
    }

    public bool CanCopy { get; set; }

    /// <summary>When set, every copy fails with it.</summary>
    public Exception? CopyFailure { get; set; }

    public List<(string From, UploadItem Item)> Copies { get; } = [];

    public Task CopyAsync(string fromPath, UploadItem item, CancellationToken ct)
    {
        if (CopyFailure is not null) throw CopyFailure;
        Remote[item.RemotePath] = Remote[fromPath];
        Copies.Add((fromPath, item));
        return Task.CompletedTask;
    }

    public byte[] Last(string path) => Log.Last(e => e.Path == path).Data;

    /// <summary>Writes <see cref="Remote"/> under <paramref name="root"/>, one file per object, as a CDN would serve it.</summary>
    public void WriteTo(string root)
    {
        foreach (var (path, data) in Remote)
        {
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, data);
        }
    }
}
