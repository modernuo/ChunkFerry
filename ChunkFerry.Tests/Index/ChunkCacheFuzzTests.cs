using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Index;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Index;

public class ChunkCacheFuzzTests : IDisposable
{
    private static readonly ChunkingParameters P = new("fastcdc-v1", 16384, 65536, 262144, 2);
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cf-ccf-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_dir, "chunkcache.bin");

    public ChunkCacheFuzzTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static Hash256 H(int seed) => new(Enumerable.Range(0, 32).Select(i => (byte)(seed * 31 + i)).ToArray());

    private static CachedFile Entry(string path, int chunks, string format = "")
    {
        var cs = Enumerable.Range(0, chunks).Select(i => new CachedChunk(H(i + path.Length), 1000 + i)).ToArray();
        return new CachedFile(path, cs.Sum(c => (long)c.Length), Now.AddMinutes(-5).Ticks, H(99), cs, FormatId: format);
    }

    private byte[] Sample()
    {
        var cache = ChunkCache.CreateEmpty(P);
        cache.Set(Entry("a.bin", 3));
        cache.Set(Entry("dir/b.uop", 2, "uop-v1"));
        cache.Set(Entry("empty.bin", 0));
        cache.Save(CachePath, Now);
        return File.ReadAllBytes(CachePath);
    }

    [Fact]
    public void Fuzz_MutatedCache_IsEmptyWithWarning_NeverThrows()
    {
        var sample = Sample();
        Assert.Equal(3, ChunkCache.Load(CachePath, P, out var w).Count);
        Assert.Null(w);
        var rng = new Random(7101);
        var rejected = 0;

        for (var i = 0; i < 1500; i++)
        {
            var file = Mutator.Bytes(sample, rng, hotBytes: 64);
            File.WriteAllBytes(CachePath, file);
            ChunkCache? cache = null;
            string? warning = null;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var ex = Mutator.Catch(() => cache = ChunkCache.Load(CachePath, P, out warning));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(ex is null, $"iteration {i}: {ex}");
            Assert.True(allocated < (64 << 10) + 8L * file.Length, $"iteration {i}: {allocated} bytes for {file.Length}");
            if (warning is not null)
            {
                rejected++;
                Assert.Equal(0, cache!.Count);
            }
        }

        Assert.InRange(rejected, 1300, 1500);
    }

    [Fact]
    public void HugeEntryOrChunkCount_RejectedWithoutAllocating()
    {
        var sample = Sample();
        // Header: magic(4) version(2) flags(2) algLen(1) alg(10) min/avg/max(12) norm(1), then the entry count.
        var countAt = 4 + 2 + 2 + 1 + "fastcdc-v1".Length + 12 + 1;
        foreach (var at in new[] { countAt, -1 })
        {
            var file = (byte[])sample.Clone();
            // -1: the first entry's chunk count, after its path ("a.bin"), format id, size, mtime and hash.
            var offset = at >= 0 ? at : countAt + 4 + 2 + 5 + 1 + 8 + 8 + 32;
            BitConverter.TryWriteBytes(file.AsSpan(offset), uint.MaxValue);
            File.WriteAllBytes(CachePath, file);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var cache = ChunkCache.Load(CachePath, P, out var warning);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < (64 << 10) + 8L * file.Length);
            Assert.Contains("exceeds file size", warning);
            Assert.Equal(0, cache.Count);
        }
    }
}
