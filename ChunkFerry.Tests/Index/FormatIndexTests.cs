using System.Buffers.Binary;
using System.Text;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.Tests.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Index;

/// <summary>The local index tiles format files the way the release's plugin does, and the cache keys on the format.</summary>
public sealed class FormatIndexTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChunkingParameters Params = ChunkingParameters.From("fastcdc-v1", ReleaseFixture.SmallChunks);
    private static readonly FormatRegistry Formats = FormatRegistry.Empty.Add(new TestUnitsFormat());
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-fidx-" + Guid.NewGuid().ToString("N"));
    private readonly FastCDCChunker _chunker = new();

    public FormatIndexTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class SyncProgress : IProgress<IndexProgress>
    {
        public IndexProgress Last;
        public void Report(IndexProgress value) => Last = value;
    }

    private void Write(string rel, byte[] data)
    {
        var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddSeconds(-60));
    }

    /// <summary>Five 3 KiB units (atomic: above MaxSize) and a 2 KiB trailing gap.</summary>
    private static byte[] UnitsFile(int seed) =>
        TestUnitsFormat.Create([.. Enumerable.Range(0, 5).Select(i => TestTrees.Random(3072, seed * 10 + i))], TestTrees.Random(2048, seed + 99));

    private static List<ChunkBoundary> PluginTiling(byte[] data, IFormatPlugin? plugin = null)
    {
        using var ms = new MemoryStream(data, writable: false);
        return (plugin ?? new TestUnitsFormat()).GetChunks(ms, ReleaseFixture.SmallChunks).ToList();
    }

    private List<ChunkBoundary> PlainTiling(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        return _chunker.Chunk(ms, ReleaseFixture.SmallChunks).ToList();
    }

    private Task<LocalChunkIndex> Build(IndexSource[] sources, ChunkCache cache, FormatRegistry? formats = null,
        SyncProgress? progress = null, CancellationToken ct = default) =>
        LocalChunkIndex.BuildAsync(_root, sources, Params, _chunker, formats ?? Formats, cache, 4, progress, ct);

    private ChunkCache NewCache() => ChunkCache.CreateEmpty(Params);

    private static void AssertIndexed(LocalChunkIndex index, string path, List<ChunkBoundary> expected)
    {
        Assert.True(index.TryGetFile(path, out var fileId));
        foreach (var c in expected)
        {
            Assert.True(index.TryFind(new Hash256(c.Hash), out var where), $"chunk at {c.Offset} not indexed");
            Assert.Equal(fileId, where.FileId);
            Assert.Equal(c.Offset, where.Offset);
            Assert.Equal(c.Length, where.Length);
        }
    }

    private static void AssertTilingsDiffer(List<ChunkBoundary> a, List<ChunkBoundary> b) =>
        Assert.False(a.Select(c => Convert.ToHexString(c.Hash)).SequenceEqual(b.Select(c => Convert.ToHexString(c.Hash))));

    [Fact]
    public async Task Index_FormatFile_ChunksEqualPluginTiling()
    {
        var data = UnitsFile(1);
        Write("pack.tu", data);
        var expected = PluginTiling(data);
        AssertTilingsDiffer(expected, PlainTiling(data));

        var index = await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], NewCache(), ct: Ct);

        AssertIndexed(index, "pack.tu", expected);
        Assert.Equal(new Hash256(System.Security.Cryptography.SHA256.HashData(data)), index.Files.Single().FileHash);
        Assert.Empty(index.Warnings);
    }

    [Fact]
    public async Task Index_PreviousOnlyFile_FormatDetectedFromHead()
    {
        var data = UnitsFile(2);
        Write("gone.tu", data);
        Write("plain.bin", TestTrees.Random(9000, 3));

        var index = await Build(
            [new IndexSource("gone.tu", null, DetectFormat: true), new IndexSource("plain.bin", null, DetectFormat: true)],
            NewCache(), ct: Ct);

        AssertIndexed(index, "gone.tu", PluginTiling(data));
        AssertIndexed(index, "plain.bin", PlainTiling(TestTrees.Random(9000, 3)));
    }

    [Fact]
    public async Task Index_ListedPlainFile_IsNotDetected()
    {
        // A listed path uses its manifest format: null means plain, even if the head looks like a format file.
        var data = UnitsFile(3);
        Write("listed.tu", data);

        var index = await Build([new IndexSource("listed.tu", null, false)], NewCache(), ct: Ct);

        AssertIndexed(index, "listed.tu", PlainTiling(data));
    }

    [Fact]
    public async Task Index_UnregisteredFormat_IndexedPlain()
    {
        var data = UnitsFile(4);
        Write("pack.tu", data);

        var index = await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], NewCache(), FormatRegistry.Empty, ct: Ct);

        AssertIndexed(index, "pack.tu", PlainTiling(data));
    }

    [Fact]
    public async Task Cache_FormatIdMismatch_IsMiss()
    {
        var data = UnitsFile(5);
        Write("pack.tu", data);
        var cache = NewCache();

        // Cached as plain, requested as test-units: re-tiled with the plugin.
        await Build([new IndexSource("pack.tu", null, false)], cache, ct: Ct);
        var second = new SyncProgress();
        var index = await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], cache, progress: second, ct: Ct);
        Assert.Equal(0, second.Last.CacheHits);
        Assert.Equal(data.Length, second.Last.BytesHashed);
        AssertIndexed(index, "pack.tu", PluginTiling(data));

        // Now cached as test-units: a hit for test-units, a miss for plain.
        var third = new SyncProgress();
        await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], cache, progress: third, ct: Ct);
        Assert.Equal(1, third.Last.CacheHits);
        Assert.Equal(0, third.Last.BytesHashed);

        var fourth = new SyncProgress();
        index = await Build([new IndexSource("pack.tu", null, false)], cache, progress: fourth, ct: Ct);
        Assert.Equal(0, fourth.Last.CacheHits);
        AssertIndexed(index, "pack.tu", PlainTiling(data));
    }

    [Fact]
    public async Task Cache_FormatId_RoundTripsThroughSave()
    {
        var data = UnitsFile(6);
        Write("pack.tu", data);
        var cache = NewCache();
        await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], cache, ct: Ct);
        var path = Path.Combine(_root, "cc.bin");
        cache.Save(path, DateTime.UtcNow);

        var loaded = ChunkCache.Load(path, Params, out var warning);
        Assert.Null(warning);
        var info = new FileInfo(Path.Combine(_root, "pack.tu"));
        Assert.True(loaded.TryGet("pack.tu", info.Length, info.LastWriteTimeUtc.Ticks, TestUnitsFormat.Id, out var hit));
        Assert.Equal(TestUnitsFormat.Id, hit.FormatId);
        // 3 KiB units exceed MaxSize: a format entry may hold chunks up to 4 MiB.
        Assert.Contains(hit.Chunks, c => c.Length > Params.MaxSize);
        Assert.False(loaded.TryGet("pack.tu", info.Length, info.LastWriteTimeUtc.Ticks, "", out _));
    }

    [Fact]
    public void Cache_PlainEntryWithChunkAboveMaxSize_IsRejected()
    {
        var path = Path.Combine(_root, "cc.bin");
        var cache = NewCache();
        var old = DateTime.UtcNow.AddHours(-1).Ticks;
        cache.Set(new CachedFile("a.bin", 3000, old, Hash256.Empty, [new CachedChunk(Hash256.Empty, 3000)]));
        cache.Save(path, DateTime.UtcNow);

        Assert.Equal(0, ChunkCache.Load(path, Params, out var warning).Count);
        Assert.NotNull(warning);
    }

    [Fact]
    public void Cache_V1File_LoadsEmptyWithWarning()
    {
        // A well-formed v1 cache (no format id per entry) with one entry.
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("CFCC"u8);
            w.Write((ushort)1);
            w.Write((ushort)0);
            var alg = Encoding.ASCII.GetBytes(Params.Algorithm);
            w.Write((byte)alg.Length);
            w.Write(alg);
            w.Write((uint)Params.MinSize);
            w.Write((uint)Params.AverageSize);
            w.Write((uint)Params.MaxSize);
            w.Write((byte)Params.Normalization);
            w.Write(1u);
            var p = "a.bin"u8.ToArray();
            w.Write((ushort)p.Length);
            w.Write(p);
            w.Write(500L);
            w.Write(DateTime.UtcNow.AddHours(-1).Ticks);
            w.Write(new byte[32]);
            w.Write(1u);
            w.Write(new byte[32]);
            w.Write(500u);
        }
        var path = Path.Combine(_root, "cc.bin");
        File.WriteAllBytes(path, ms.ToArray());

        var cache = ChunkCache.Load(path, Params, out var warning);

        Assert.Equal(0, cache.Count);
        Assert.NotNull(warning);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("does-not-tile")]
    [InlineData("throws-lazily")]
    [InlineData("cancels")] // the plugin's own OperationCanceledException, the index's token not cancelled
    public async Task Index_PluginFailure_IndexedPlainWithWarning(string mode)
    {
        var data = UnitsFile(7);
        Write("pack.tu", data);
        var broken = FormatRegistry.Empty.Add(new BrokenFormat(mode));
        var cache = NewCache();

        var index = await Build([new IndexSource("pack.tu", BrokenFormat.Id, false)], cache, broken, ct: Ct);

        AssertIndexed(index, "pack.tu", PlainTiling(data));
        var warning = Assert.Single(index.Warnings);
        Assert.Equal("pack.tu", warning.Path);
        Assert.Equal(PatchWarningCodes.FormatPluginFailed, warning.Code);
        // A degraded file is not cached: the plugin is tried again next run.
        Assert.Equal(0, cache.Count);
    }

    [Theory]
    [InlineData("detect-throws")]
    [InlineData("detect-cancels")]
    public async Task Index_DetectThrows_IndexedPlainWithWarning(string mode)
    {
        var data = UnitsFile(8);
        Write("gone.tu", data);
        var broken = FormatRegistry.Empty.Add(new BrokenFormat(mode));

        var index = await Build([new IndexSource("gone.tu", null, DetectFormat: true)], NewCache(), broken, ct: Ct);

        AssertIndexed(index, "gone.tu", PlainTiling(data));
        Assert.Equal(PatchWarningCodes.FormatPluginFailed, Assert.Single(index.Warnings).Code);
    }

    [Fact]
    public async Task Index_PluginCancellation_Propagates()
    {
        // The index's token is cancelled while the plugin runs (the plugin observes it and throws): that is the caller's
        // cancellation, not a plugin failure, so it propagates instead of degrading. Degrading would also end in an
        // OperationCanceledException (the plain pass checks the token), so the plain chunker records whether it ran.
        Write("pack.tu", UnitsFile(9));
        using var cts = new CancellationTokenSource();
        var cancelling = FormatRegistry.Empty.Add(new BrokenFormat("cancels-token", cts));
        var plain = new RecordingChunker(_chunker);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LocalChunkIndex.BuildAsync(_root,
            [new IndexSource("pack.tu", BrokenFormat.Id, false)], Params, plain, cancelling, NewCache(), 1, null, cts.Token));
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(0, plain.Calls);
    }

    /// <summary>The plain chunker, counting the files it is asked to cut.</summary>
    private sealed class RecordingChunker(IChunker inner) : IChunker
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string AlgorithmId => inner.AlgorithmId;

        public IEnumerable<ChunkBoundary> Chunk(Stream input, ChunkingOptions options)
        {
            Interlocked.Increment(ref _calls);
            return inner.Chunk(input, options);
        }
    }

    [Fact]
    public async Task Index_TruncatedFormatFile_IsOpaque()
    {
        var data = UnitsFile(10);
        var truncated = data[..(data.Length - 2048 - 1500)]; // mid last unit
        Write("pack.tu", truncated);

        var index = await Build([new IndexSource("pack.tu", TestUnitsFormat.Id, false)], NewCache(), ct: Ct);

        AssertIndexed(index, "pack.tu", PlainTiling(truncated));
        Assert.Empty(index.Warnings);
    }

    private sealed class BrokenFormat(string mode, CancellationTokenSource? cancel = null) : IFormatPlugin
    {
        public const string Id = "broken";
        public string FormatId => Id;

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => mode switch
        {
            "detect-throws" => throw new InvalidOperationException("detect bug"),
            "detect-cancels" => throw new OperationCanceledException("plugin's own cancellation"),
            _ => head.StartsWith("TU01"u8),
        };

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options) => mode switch
        {
            "throws" => throw new IndexOutOfRangeException("plugin bug"),
            "cancels" => throw new OperationCanceledException("plugin's own cancellation"),
            "cancels-token" => CancelThenThrow(cancel!),
            "throws-lazily" => Lazily(file),
            _ => [new ChunkBoundary(0, 10, new byte[32])], // covers 10 bytes of a larger file
        };

        private static IEnumerable<ChunkBoundary> CancelThenThrow(CancellationTokenSource cts)
        {
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
            return [];
        }

        private static IEnumerable<ChunkBoundary> Lazily(Stream file)
        {
            yield return new ChunkBoundary(0, 1, new byte[32]);
            throw new EndOfStreamException("plugin bug");
        }
    }
}
