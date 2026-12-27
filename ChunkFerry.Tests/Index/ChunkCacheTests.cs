using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Index;

namespace ChunkFerry.Tests.Index;

public class ChunkCacheTests : IDisposable
{
    private static readonly ChunkingParameters P64 = new("fastcdc-v1", 16384, 65536, 262144, 2);
    private static readonly ChunkingParameters P16 = new("fastcdc-v1", 4096, 16384, 65536, 2);
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cf-cc-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_dir, "chunkcache.bin");

    public ChunkCacheTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static Hash256 H(byte b) => new(Enumerable.Repeat(b, 32).ToArray());

    private static CachedFile Entry(string path, long ageSeconds = 60, int chunks = 3)
    {
        var cs = Enumerable.Range(0, chunks).Select(i => new CachedChunk(H((byte)(i + 1)), 1000 + i)).ToArray();
        return new CachedFile(path, cs.Sum(c => (long)c.Length), Now.AddSeconds(-ageSeconds).Ticks, H(9), cs);
    }

    [Fact]
    public void Cache_RoundTrips()
    {
        var cache = ChunkCache.Load(CachePath, P64, out var w0);
        Assert.Null(w0);
        var a = Entry("a.bin");
        var b = Entry("dir/b.bin", chunks: 0);
        cache.Set(a);
        cache.Set(b);
        cache.Save(CachePath, Now);

        var loaded = ChunkCache.Load(CachePath, P64, out var warning);
        Assert.Null(warning);
        Assert.True(loaded.TryGet("a.bin", a.Size, a.LastWriteUtcTicks, "", out var got));
        Assert.Equal(a.FileHash, got.FileHash);
        Assert.Equal(a.Chunks, got.Chunks);
        Assert.True(loaded.TryGet("dir/b.bin", 0, b.LastWriteUtcTicks, "", out _));
        Assert.False(loaded.TryGet("a.bin", a.Size + 1, a.LastWriteUtcTicks, "", out _));
        Assert.False(loaded.TryGet("a.bin", a.Size, a.LastWriteUtcTicks + 1, "", out _));
    }

    [Fact]
    public void Cache_ParamsChanged_IsEmpty()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("a.bin"));
        cache.Save(CachePath, Now);

        var loaded = ChunkCache.Load(CachePath, P16, out var warning);
        Assert.Equal(0, loaded.Count);
        Assert.NotNull(warning);
    }

    [Fact]
    public void Cache_Corrupt_IsEmptyWithWarning()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("a.bin"));
        cache.Set(Entry("b.bin"));
        cache.Save(CachePath, Now);
        var bytes = File.ReadAllBytes(CachePath);

        var bad = Path.Combine(_dir, "bad.bin");
        for (var len = 0; len < bytes.Length; len++)
        {
            File.WriteAllBytes(bad, bytes[..len]);
            var loaded = ChunkCache.Load(bad, P64, out var warning);
            Assert.Equal(0, loaded.Count);
            Assert.NotNull(warning);
        }

        var rng = new Random(42);
        for (var i = 0; i < 300; i++)
        {
            var copy = (byte[])bytes.Clone();
            copy[rng.Next(copy.Length)] ^= (byte)rng.Next(1, 256);
            File.WriteAllBytes(bad, copy);
            _ = ChunkCache.Load(bad, P64, out _); // must not throw
        }
    }

    [Fact]
    public void Cache_AnyChangedByte_IsEmptyWithWarning()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("a.bin"));
        cache.Set(Entry("b.bin", chunks: 0));
        cache.Save(CachePath, Now);
        var bytes = File.ReadAllBytes(CachePath);

        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] ^= 0x01;
            File.WriteAllBytes(CachePath, bytes);
            Assert.True(ChunkCache.Load(CachePath, P64, out var warning).Count == 0 && warning is not null, $"byte {i}");
            bytes[i] ^= 0x01;
        }
    }

    [Fact]
    public void Cache_HugeCountsRejectedWithoutAllocating()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("a.bin", chunks: 1));
        cache.Save(CachePath, Now);
        var bytes = File.ReadAllBytes(CachePath);

        // Header: 4 magic + 2 + 2 + 1 + algLen + 4*3 + 1, then u32 entryCount.
        var countAt = 4 + 2 + 2 + 1 + "fastcdc-v1".Length + 12 + 1;
        var hugeEntries = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(hugeEntries.AsSpan(countAt), uint.MaxValue);
        File.WriteAllBytes(CachePath, hugeEntries);
        Assert.Equal(0, ChunkCache.Load(CachePath, P64, out var w1).Count);
        Assert.NotNull(w1);

        // First entry: u16 pathLen + "a.bin" + u8 formatLen ("") + i64 + i64 + 32, then u32 chunkCount.
        var chunkCountAt = countAt + 4 + 2 + "a.bin".Length + 1 + 8 + 8 + 32;
        var hugeChunks = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(hugeChunks.AsSpan(chunkCountAt), uint.MaxValue);
        File.WriteAllBytes(CachePath, hugeChunks);
        Assert.Equal(0, ChunkCache.Load(CachePath, P64, out var w2).Count);
        Assert.NotNull(w2);
    }

    [Fact]
    public void Cache_UnsafeEntryPath_IsRejected()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("../x"));
        cache.Save(CachePath, Now);
        Assert.Equal(0, ChunkCache.Load(CachePath, P64, out var warning).Count);
        Assert.NotNull(warning);
    }

    [Fact]
    public void Cache_Save_DropsRacyEntries()
    {
        var cache = ChunkCache.Load(CachePath, P64, out _);
        cache.Set(Entry("old.bin", ageSeconds: 3));
        cache.Set(Entry("racy.bin", ageSeconds: 1));
        cache.Set(Entry("future.bin", ageSeconds: -10));
        cache.Save(CachePath, Now);

        var loaded = ChunkCache.Load(CachePath, P64, out _);
        Assert.Equal(1, loaded.Count);
        var old = Entry("old.bin", ageSeconds: 3);
        Assert.True(loaded.TryGet("old.bin", old.Size, old.LastWriteUtcTicks, "", out _));
    }
}
