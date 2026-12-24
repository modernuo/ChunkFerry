using System.Net;
using ChunkFerry.Common.Storage;

namespace ChunkFerry.SDK.Storage;

/// <summary>Whole-object reads of small files (manifests, signatures, channel pointers) with a size cap.</summary>
internal static class CappedRead
{
    /// <summary>
    /// Reads at most <paramref name="cap"/> + 1 bytes; a longer body yields a result longer than the cap without
    /// buffering the rest (a hostile server may omit or lie in Content-Length). Memory grows with the bytes actually
    /// received, never beyond the cap + 1.
    /// </summary>
    public static async Task<byte[]> ReadAsync(IStorageProvider storage, string path, long cap, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cap);
        await using var stream = await storage.GetAsync(path, ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[(int)Math.Min(81920, cap + 1)];
        long limit = cap + 1;
        while (buffer.Length < limit)
        {
            var want = (int)Math.Min(chunk.Length, limit - buffer.Length);
            var n = await stream.ReadAsync(chunk.AsMemory(0, want), ct).ConfigureAwait(false);
            if (n == 0) break;
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// Whether a storage read failed because the object does not exist: HTTP 404 or 403 (static hosts such as S3/R2
    /// answer 403 for a missing key without list permission) or <see cref="FileNotFoundException"/> (local storage).
    /// Transient HTTP failures never match.
    /// </summary>
    public static bool IsNotFound(Exception ex) =>
        ex is FileNotFoundException
        || ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden };
}
