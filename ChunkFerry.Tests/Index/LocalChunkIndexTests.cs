using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Index;

public class LocalChunkIndexTests : IDisposable
{
    private static readonly ChunkingParameters Params = ChunkingParameters.From("fastcdc-v1", ReleaseFixture.SmallChunks);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-idx-" + Guid.NewGuid().ToString("N"));
    private readonly FastCDCChunker _chunker = new();

    public LocalChunkIndexTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class SyncProgress : IProgress<IndexProgress>
    {
        public IndexProgress Last;
        public void Report(IndexProgress value) => Last = value;
    }

    private string Write(string rel, byte[] data, int ageSeconds = 60)
    {
        var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddSeconds(-ageSeconds));
        return full;
    }

    private static byte[] Random(int seed, int length)
    {
        var b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    private Task<LocalChunkIndex> Build(string[] paths, ChunkCache cache, SyncProgress? progress = null) =>
        LocalChunkIndex.BuildAsync(_root, Sources(paths), Params, _chunker, FormatRegistry.Empty, cache, 4, progress, CancellationToken.None);

    private static IndexSource[] Sources(params string[] paths) => paths.Select(p => new IndexSource(p, null, false)).ToArray();

    private ChunkCache NewCache() => ChunkCache.Load(Path.Combine(_root, "cc.bin"), Params, out _);

    [Fact]
    public async Task Index_UsesCache_WhenKeyMatches()
    {
        Write("a.bin", Random(1, 20000));
        Write("d/b.bin", Random(2, 30000));
        var cache = NewCache();

        var first = new SyncProgress();
        await Build(["a.bin", "d/b.bin"], cache, first);
        Assert.Equal(50000, first.Last.BytesHashed);
        Assert.Equal(0, first.Last.CacheHits);

        var second = new SyncProgress();
        var index = await Build(["a.bin", "d/b.bin"], cache, second);
        Assert.Equal(0, second.Last.BytesHashed);
        Assert.Equal(2, second.Last.CacheHits);
        Assert.Equal(2, second.Last.FilesDone);
        Assert.Equal(2, index.Files.Count);
    }

    [Fact]
    public async Task Index_RehashesWhenMtimeChanges()
    {
        var full = Write("a.bin", Random(1, 20000));
        var cache = NewCache();
        await Build(["a.bin"], cache);

        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddSeconds(-120));
        var p = new SyncProgress();
        await Build(["a.bin"], cache, p);
        Assert.Equal(20000, p.Last.BytesHashed);
        Assert.Equal(0, p.Last.CacheHits);
    }

    [Fact]
    public async Task Index_FindsChunkInOtherFile()
    {
        var a = Random(7, 40000);
        var b = Random(8, 10000).Concat(a.AsSpan(10000, 20000).ToArray()).Concat(Random(9, 10000)).ToArray();
        Write("a.bin", a);
        Write("b.bin", b);
        var index = await Build(["a.bin", "b.bin"], NewCache());

        var listA = _chunker.Chunk(new MemoryStream(a), ReleaseFixture.SmallChunks).ToList();
        var listB = _chunker.Chunk(new MemoryStream(b), ReleaseFixture.SmallChunks).ToList();
        var shared = listA.Select(c => new Hash256(c.Hash)).Intersect(listB.Select(c => new Hash256(c.Hash))).ToList();
        Assert.NotEmpty(shared);

        foreach (var hash in shared)
        {
            Assert.True(index.TryFind(hash, out var where));
            var file = index.Files[where.FileId];
            var buf = new byte[where.Length];
            using (var fs = File.OpenRead(file.FullPath))
            {
                fs.Seek(where.Offset, SeekOrigin.Begin);
                fs.ReadExactly(buf);
            }
            Assert.Equal(hash, new Hash256(System.Security.Cryptography.SHA256.HashData(buf)));
        }
        Assert.True(index.TryGetFile("b.bin", out var id));
        Assert.Equal("b.bin", index.Files[id].Path);
    }

    [Fact]
    public async Task Index_SkipsMissingAndInvalidPaths()
    {
        Write("ok.bin", Random(1, 3000));
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, "cf-outside-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(outside, Random(5, 3000));
        try
        {
            var index = await Build(["ok.bin", "../" + Path.GetFileName(outside), "missing.bin", "/abs", "a\\b", ".chunkferry/state.json"], NewCache());
            Assert.Single(index.Files);
            Assert.Equal("ok.bin", index.Files[0].Path);
        }
        finally { File.Delete(outside); }
    }

    private static bool TryJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode == 0 && Directory.Exists(link);
    }

    private static bool TryDirSymlink(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool TryFileSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task AssertLinkedDirIsSkipped(Func<string, string, bool> make)
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), "cf-outdir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        File.WriteAllBytes(Path.Combine(outsideDir, "secret.bin"), Random(3, 3000));
        try
        {
            if (!make(Path.Combine(_root, "link"), outsideDir)) Assert.Skip("link creation not permitted");
            var index = await Build(["link/secret.bin"], NewCache());
            Assert.Empty(index.Files);
        }
        finally
        {
            if (Directory.Exists(Path.Combine(_root, "link"))) Directory.Delete(Path.Combine(_root, "link"));
            Directory.Delete(outsideDir, true);
        }
    }

    [Fact]
    public Task Index_DoesNotFollowJunctionOutOfRoot()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("junctions are Windows-only");
        return AssertLinkedDirIsSkipped(TryJunction);
    }

    [Fact]
    public Task Index_DoesNotFollowDirSymlinkOutOfRoot() => AssertLinkedDirIsSkipped(TryDirSymlink);

    [Fact]
    public async Task Index_DoesNotFollowFileSymlink()
    {
        var outside = Path.Combine(Path.GetTempPath(), "cf-outf-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(outside, Random(4, 3000));
        try
        {
            if (!TryFileSymlink(Path.Combine(_root, "leaf.bin"), outside)) Assert.Skip("symlink creation not permitted");
            var index = await Build(["leaf.bin"], NewCache());
            Assert.Empty(index.Files);
        }
        finally { File.Delete(outside); }
    }

    private sealed class ActionProgress(Action<IndexProgress> a) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => a(value);
    }

    [Fact]
    public async Task Index_FileDeletedMidIndex_IsSkipped()
    {
        Write("a.bin", Random(1, 5000));
        var b = Write("b.bin", Random(2, 5000));
        Write("c.bin", Random(3, 5000));
        var deleted = false;
        var progress = new ActionProgress(_ =>
        {
            if (deleted) return;
            deleted = true;
            File.Delete(b);
        });
        var index = await LocalChunkIndex.BuildAsync(_root, Sources("a.bin", "b.bin", "c.bin"), Params, _chunker, FormatRegistry.Empty, NewCache(), 1,
            progress, CancellationToken.None);
        Assert.Equal(["a.bin", "c.bin"], index.Files.Select(f => f.Path).ToArray());
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Index_RacyRule_UsesTimeFileWasObserved()
    {
        var full = Write("a.bin", Random(1, 5000));
        var mtime = File.GetLastWriteTimeUtc(full);
        var cache = NewCache();
        // Observed 1 s after the write: racy even though Save's own clock is far later.
        await LocalChunkIndex.BuildAsync(_root, Sources("a.bin"), Params, _chunker, FormatRegistry.Empty, cache, 1, null, CancellationToken.None,
            new FixedTime(new DateTimeOffset(mtime.AddSeconds(1), TimeSpan.Zero)));
        var path = Path.Combine(_root, "cc.bin");
        cache.Save(path, DateTime.UtcNow.AddHours(1));
        Assert.Equal(0, ChunkCache.Load(path, Params, out _).Count);

        // Observed 10 s after the write: safe.
        var cache2 = NewCache();
        await LocalChunkIndex.BuildAsync(_root, Sources("a.bin"), Params, _chunker, FormatRegistry.Empty, cache2, 1, null, CancellationToken.None,
            new FixedTime(new DateTimeOffset(mtime.AddSeconds(10), TimeSpan.Zero)));
        cache2.Save(path, mtime);
        Assert.Equal(1, ChunkCache.Load(path, Params, out _).Count);
    }

    [Fact]
    public async Task Index_EmptyFile_HasHashNoChunks()
    {
        Write("empty.bin", []);
        var cache = NewCache();
        var index = await Build(["empty.bin"], cache);
        Assert.Single(index.Files);
        Assert.Equal(0, index.Files[0].Size);
        Assert.Equal(new Hash256(System.Security.Cryptography.SHA256.HashData([])), index.Files[0].FileHash);
        Assert.False(index.TryFind(Hash256.Empty, out _));
    }
}
