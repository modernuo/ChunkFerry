using ChunkFerry.Common.Chunking;
using ChunkFerry.SDK.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Formats;

/// <summary>Allocation bounds for a format plugin's <c>GetChunks</c> (hostile-input tests).</summary>
internal static class PluginAllocation
{
    /// <summary>
    /// Enumerates the plugin's chunks of <paramref name="file"/> without keeping them, returning the bytes allocated on
    /// this thread (after a warm-up run) and the chunk count.
    /// </summary>
    public static (long Allocated, int Chunks) GetChunksAllocation(IFormatPlugin plugin, byte[] file, ChunkingOptions? options = null)
    {
        options ??= ReleaseFixture.SmallChunks;
        using var ms = new MemoryStream(file, writable: false);
        foreach (var _ in plugin.GetChunks(ms, options)) { }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var count = 0;
        foreach (var _ in plugin.GetChunks(ms, options)) count++;
        return (GC.GetAllocatedBytesForCurrentThread() - before, count);
    }

    /// <summary>
    /// GetChunks allocation stays within 4 MiB + 2 × the file length, plus 64 B per emitted chunk: each chunk's 32-byte
    /// hash array is output, not work, and a crafted file can make a chunk of every byte or two.
    /// </summary>
    public static void GetChunksAllocationBounded(IFormatPlugin plugin, byte[] file, ChunkingOptions? options = null)
    {
        var (allocated, chunks) = GetChunksAllocation(plugin, file, options);
        var limit = (4L << 20) + 2L * file.Length + 64L * chunks;
        Assert.True(allocated < limit, $"GetChunks allocated {allocated} bytes for a {file.Length}-byte file ({chunks} chunks; limit {limit})");
    }
}
